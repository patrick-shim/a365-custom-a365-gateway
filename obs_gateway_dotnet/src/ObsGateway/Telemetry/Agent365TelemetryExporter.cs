using System.Diagnostics;
using System.Net;
using Microsoft.OpenTelemetry;
using ObsGateway.Auth;
using OpenTelemetry;
using OpenTelemetry.Trace;

using A365AgentDetails = Microsoft.Agents.A365.Observability.Runtime.Tracing.Contracts.AgentDetails;
using A365BaggageBuilder = Microsoft.Agents.A365.Observability.Runtime.Common.BaggageBuilder;
using A365CallerDetails = Microsoft.Agents.A365.Observability.Runtime.Tracing.Contracts.CallerDetails;
using A365Channel = Microsoft.Agents.A365.Observability.Runtime.Tracing.Contracts.Channel;
using A365InferenceCallDetails = Microsoft.Agents.A365.Observability.Runtime.Tracing.Contracts.InferenceCallDetails;
using A365InferenceOperationType = Microsoft.Agents.A365.Observability.Runtime.Tracing.Contracts.InferenceOperationType;
using A365InferenceScope = Microsoft.Agents.A365.Observability.Runtime.Tracing.Scopes.InferenceScope;
using A365InvokeAgentScope = Microsoft.Agents.A365.Observability.Runtime.Tracing.Scopes.InvokeAgentScope;
using A365InvokeAgentScopeDetails = Microsoft.Agents.A365.Observability.Runtime.Tracing.Contracts.InvokeAgentScopeDetails;
using A365Request = Microsoft.Agents.A365.Observability.Runtime.Tracing.Contracts.Request;
using A365UserDetails = Microsoft.Agents.A365.Observability.Runtime.Tracing.Contracts.UserDetails;

namespace ObsGateway.Telemetry;

public interface ITelemetryExporter
{
    Task<string> ExportAsync(
        TelemetryEvent telemetryEvent,
        CancellationToken cancellationToken = default);

    bool ForceFlush(int timeoutMilliseconds = 30_000);
}

/// <summary>
/// Replaceable wrapper around the OpenTelemetry provider lifecycle.
/// </summary>
public interface ITelemetryRuntime : IDisposable
{
    bool ForceFlush(int timeoutMilliseconds);
}

/// <summary>
/// Converts a validated inference event into nested Agent 365 invoke-agent and
/// inference spans.
/// </summary>
public sealed class Agent365TelemetryExporter : ITelemetryExporter, IDisposable
{
    private readonly ObservabilityConfig _config;
    private readonly IAgentTokenProvider _tokens;
    private readonly ITelemetryRuntime _runtime;
    private readonly A365AgentDetails _agentDetails;
    private int _disposed;

    public Agent365TelemetryExporter(
        ObservabilityConfig config,
        IAgentTokenProvider tokens)
        : this(config, tokens, CreateRuntime(config, tokens))
    {
    }

    /// <summary>
    /// Creates an exporter with a replaceable telemetry runtime for tests.
    /// </summary>
    public Agent365TelemetryExporter(
        ObservabilityConfig config,
        IAgentTokenProvider tokens,
        ITelemetryRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(runtime);

        _config = config;
        _tokens = tokens;
        _runtime = runtime;
        _agentDetails = new A365AgentDetails(
            agentId: config.Agent.AgentId,
            agentName: config.Agent.AgentName,
            agentDescription: config.Agent.AgentDescription,
            agentBlueprintId: config.Agent.AgentBlueprintId,
            tenantId: config.Agent.TenantId);
    }

    public async Task<string> ExportAsync(
        TelemetryEvent telemetryEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(telemetryEvent);
        ThrowIfDisposed();

        if (_config.RemoteExportEnabled)
        {
            // The resolver intentionally serves the cached value synchronously
            // from the exporter's perspective. Refresh it before spans exist so
            // the batch produced by this event always has a current token.
            await _tokens.RefreshObservabilityTokenAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        RecordSpans(telemetryEvent);

        if (!ForceFlush(_config.ExporterTimeoutMilliseconds))
        {
            throw new TimeoutException(
                "Timed out while flushing Agent 365 observability spans");
        }

        return telemetryEvent.EventId;
    }

    public bool ForceFlush(int timeoutMilliseconds = 30_000)
    {
        ThrowIfDisposed();
        if (timeoutMilliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeoutMilliseconds),
                "Flush timeout must be greater than zero");
        }

        return _runtime.ForceFlush(timeoutMilliseconds);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _runtime.Dispose();
    }

    private void RecordSpans(TelemetryEvent telemetryEvent)
    {
        // ASP.NET Core creates an ambient transport Activity even when its
        // instrumentation is disabled. The other gateway implementations do
        // not parent Agent 365 spans to that internal HTTP activity, so start
        // the explicit invoke-agent span as the trace root here as well.
        var ambientActivity = Activity.Current;
        try
        {
            Activity.Current = null;
            RecordSpansWithoutAmbientParent(telemetryEvent);
        }
        finally
        {
            Activity.Current = ambientActivity;
        }
    }

    private void RecordSpansWithoutAmbientParent(TelemetryEvent telemetryEvent)
    {
        var userIp = IPAddress.TryParse(
            telemetryEvent.Caller.ClientIp,
            out var parsedIp)
            ? parsedIp
            : null;
        var userDetails = new A365UserDetails(
            userId: telemetryEvent.Caller.UserId,
            userEmail: telemetryEvent.Caller.Email,
            userName: telemetryEvent.Caller.Name,
            userClientIP: userIp);
        var callerDetails = new A365CallerDetails(userDetails);
        var endpoint = CreateEndpointUri(telemetryEvent.Endpoint);
        var request = new A365Request(
            content: telemetryEvent.UserInput,
            sessionId: telemetryEvent.SessionId,
            channel: new A365Channel(telemetryEvent.Channel),
            conversationId: telemetryEvent.ConversationId);
        var inferenceDetails = new A365InferenceCallDetails(
            A365InferenceOperationType.Chat,
            telemetryEvent.Model,
            telemetryEvent.ProviderName);
        var recordedError = telemetryEvent.Error is null
            ? null
            : new InvalidOperationException(
                $"{telemetryEvent.Error.ErrorType}: " +
                telemetryEvent.Error.Message);

        var baggageBuilder = new A365BaggageBuilder()
            .TenantId(_config.Agent.TenantId)
            .AgentId(_config.Agent.AgentId)
            .AgentName(_config.Agent.AgentName)
            .AgentDescription(_config.Agent.AgentDescription)
            .AgentBlueprintId(_config.Agent.AgentBlueprintId)
            .ConversationId(telemetryEvent.ConversationId)
            .SessionId(telemetryEvent.SessionId)
            .ChannelName(telemetryEvent.Channel)
            .UserId(telemetryEvent.Caller.UserId)
            .UserEmail(telemetryEvent.Caller.Email)
            .UserName(telemetryEvent.Caller.Name)
            .InvokeAgentServer(
                telemetryEvent.Endpoint.Hostname,
                telemetryEvent.Endpoint.Port);
        if (userIp is not null)
        {
            baggageBuilder.UserClientIp(userIp);
        }

        using var baggage = baggageBuilder.Build();
        using var invokeScope = A365InvokeAgentScope.Start(
            request,
            new A365InvokeAgentScopeDetails(endpoint),
            _agentDetails,
            callerDetails);
        invokeScope.RecordInputMessages([telemetryEvent.UserInput]);

        using (var inferenceScope = A365InferenceScope.Start(
                   request,
                   inferenceDetails,
                   _agentDetails,
                   userDetails))
        {
            inferenceScope.RecordInputMessages([telemetryEvent.UserInput]);
            if (telemetryEvent.Output.Length > 0)
            {
                inferenceScope.RecordOutputMessages([telemetryEvent.Output]);
            }

            if (telemetryEvent.Usage.InputTokens is { } inputTokens)
            {
                inferenceScope.RecordInputTokens(inputTokens);
            }

            if (telemetryEvent.Usage.OutputTokens is { } outputTokens)
            {
                inferenceScope.RecordOutputTokens(outputTokens);
            }

            if (!string.IsNullOrEmpty(telemetryEvent.FinishReason))
            {
                inferenceScope.RecordFinishReasons([telemetryEvent.FinishReason]);
            }

            if (recordedError is not null)
            {
                inferenceScope.RecordError(recordedError);
            }
        }

        if (telemetryEvent.Output.Length > 0)
        {
            invokeScope.RecordOutputMessages([telemetryEvent.Output]);
        }

        if (recordedError is not null)
        {
            invokeScope.RecordError(recordedError);
        }
    }

    private static ITelemetryRuntime CreateRuntime(
        ObservabilityConfig config,
        IAgentTokenProvider tokens)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(tokens);

        if (!config.Enabled &&
            !config.RemoteExportEnabled &&
            !config.ConsoleEnabled)
        {
            return NullTelemetryRuntime.Instance;
        }

        var sdk = OpenTelemetrySdk.Create(builder =>
            builder.UseMicrosoftOpenTelemetry(options =>
            {
                var targets = ExportTarget.None;
                if (config.RemoteExportEnabled)
                {
                    targets |= ExportTarget.Agent365;
                }

                if (config.ConsoleEnabled)
                {
                    targets |= ExportTarget.Console;
                }

                // Set explicitly so unrelated OTEL_* or Azure Monitor settings
                // cannot silently add exporters to this gateway.
                options.Exporters = targets;
                options.Agent365.TokenResolver =
                    tokens.ResolveObservabilityTokenAsync;
                options.Agent365.UseS2SEndpoint = config.UseS2SEndpoint;
                options.Agent365.ScheduledDelayMilliseconds = 1_000;
                options.Agent365.ExporterTimeoutMilliseconds =
                    config.ExporterTimeoutMilliseconds;

                // The gateway receives completed calls; it does not perform the
                // inference itself. Capture only its explicit Agent 365 scopes.
                options.Instrumentation.EnableTracing = true;
                options.Instrumentation.EnableMetrics = false;
                options.Instrumentation.EnableLogging = false;
                options.Instrumentation.EnableAspNetCoreInstrumentation = false;
                options.Instrumentation.EnableHttpClientInstrumentation = false;
                options.Instrumentation.EnableSqlClientInstrumentation = false;
                options.Instrumentation.EnableAzureSdkInstrumentation = false;
                options.Instrumentation.EnableOpenAIInstrumentation = false;
                options.Instrumentation.EnableSemanticKernelInstrumentation =
                    false;
                options.Instrumentation.EnableAgentFrameworkInstrumentation =
                    false;
                options.Instrumentation.EnableAgent365Instrumentation = true;
            }));

        return new OpenTelemetryRuntime(sdk);
    }

    private static Uri CreateEndpointUri(InferenceEndpoint endpoint)
    {
        try
        {
            return new UriBuilder(
                Uri.UriSchemeHttps,
                endpoint.Hostname,
                endpoint.Port).Uri;
        }
        catch (UriFormatException exception)
        {
            throw new TelemetryEventValidationException(
                $"inference_endpoint.hostname is invalid: {exception.Message}");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
    }

    private sealed class OpenTelemetryRuntime(OpenTelemetrySdk sdk)
        : ITelemetryRuntime
    {
        public bool ForceFlush(int timeoutMilliseconds) =>
            sdk.TracerProvider.ForceFlush(timeoutMilliseconds);

        public void Dispose() => sdk.Dispose();
    }

    private sealed class NullTelemetryRuntime : ITelemetryRuntime
    {
        public static readonly NullTelemetryRuntime Instance = new();

        private NullTelemetryRuntime()
        {
        }

        public bool ForceFlush(int timeoutMilliseconds) => true;

        public void Dispose()
        {
        }
    }
}
