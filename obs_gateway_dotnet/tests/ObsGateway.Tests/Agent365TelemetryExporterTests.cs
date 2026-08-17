using ObsGateway.Auth;
using ObsGateway.Telemetry;

namespace ObsGateway.Tests;

public sealed class Agent365TelemetryExporterTests
{
    [Fact]
    public async Task ExportAsync_RefreshesRemoteToken_RecordsErrorAndFlushes()
    {
        var tokens = new FakeTokenProvider();
        var runtime = new FakeTelemetryRuntime();
        using var exporter = new Agent365TelemetryExporter(
            Config(remoteExportEnabled: true, timeoutMilliseconds: 1_234),
            tokens,
            runtime);
        using var cancellation = new CancellationTokenSource();
        var telemetryEvent = Event() with
        {
            Error = new TelemetryError("ProviderError", "model unavailable"),
        };

        var eventId = await exporter.ExportAsync(
            telemetryEvent,
            cancellation.Token);

        Assert.Equal("event-1", eventId);
        Assert.Equal(1, tokens.RefreshCalls);
        Assert.Equal(cancellation.Token, tokens.LastRefreshCancellationToken);
        Assert.Equal([1_234], runtime.FlushTimeouts);
    }

    [Fact]
    public async Task ExportAsync_WhenRemoteExportIsDisabled_SkipsRefreshButFlushes()
    {
        var tokens = new FakeTokenProvider();
        var runtime = new FakeTelemetryRuntime();
        using var exporter = new Agent365TelemetryExporter(
            Config(remoteExportEnabled: false, timeoutMilliseconds: 987),
            tokens,
            runtime);

        var eventId = await exporter.ExportAsync(Event());

        Assert.Equal("event-1", eventId);
        Assert.Equal(0, tokens.RefreshCalls);
        Assert.Equal([987], runtime.FlushTimeouts);
    }

    [Fact]
    public async Task ExportAsync_WhenTokenRefreshFails_DoesNotRecordOrFlush()
    {
        var expected = new InvalidOperationException("token unavailable");
        var tokens = new FakeTokenProvider
        {
            RefreshHandler = _ => Task.FromException(expected),
        };
        var runtime = new FakeTelemetryRuntime();
        using var exporter = new Agent365TelemetryExporter(
            Config(remoteExportEnabled: true),
            tokens,
            runtime);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => exporter.ExportAsync(Event()));

        Assert.Same(expected, error);
        Assert.Equal(1, tokens.RefreshCalls);
        Assert.Empty(runtime.FlushTimeouts);
    }

    [Fact]
    public async Task ExportAsync_WhenForceFlushFails_ThrowsTimeout()
    {
        var tokens = new FakeTokenProvider();
        var runtime = new FakeTelemetryRuntime { FlushResult = false };
        using var exporter = new Agent365TelemetryExporter(
            Config(remoteExportEnabled: true, timeoutMilliseconds: 321),
            tokens,
            runtime);

        var error = await Assert.ThrowsAsync<TimeoutException>(
            () => exporter.ExportAsync(Event()));

        Assert.Equal(
            "Timed out while flushing Agent 365 observability spans",
            error.Message);
        Assert.Equal(1, tokens.RefreshCalls);
        Assert.Equal([321], runtime.FlushTimeouts);
    }

    [Fact]
    public void ForceFlush_DelegatesExplicitTimeoutAndRejectsInvalidTimeout()
    {
        var tokens = new FakeTokenProvider();
        var runtime = new FakeTelemetryRuntime();
        using var exporter = new Agent365TelemetryExporter(
            Config(remoteExportEnabled: false),
            tokens,
            runtime);

        Assert.True(exporter.ForceFlush(456));
        Assert.Equal([456], runtime.FlushTimeouts);
        var error = Assert.Throws<ArgumentOutOfRangeException>(
            () => exporter.ForceFlush(0));
        Assert.Equal("timeoutMilliseconds", error.ParamName);
        Assert.Equal([456], runtime.FlushTimeouts);
    }

    [Fact]
    public async Task Dispose_DisposesRuntimeAndRejectsFurtherOperations()
    {
        var tokens = new FakeTokenProvider();
        var runtime = new FakeTelemetryRuntime();
        var exporter = new Agent365TelemetryExporter(
            Config(remoteExportEnabled: false),
            tokens,
            runtime);

        exporter.Dispose();
        exporter.Dispose();

        Assert.Equal(1, runtime.DisposeCalls);
        Assert.Throws<ObjectDisposedException>(() => exporter.ForceFlush());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => exporter.ExportAsync(Event()));
    }

    private static ObservabilityConfig Config(
        bool remoteExportEnabled,
        int timeoutMilliseconds = 30_000) =>
        new(
            Enabled: true,
            RemoteExportEnabled: remoteExportEnabled,
            ConsoleEnabled: false,
            UseS2SEndpoint: true,
            ExporterTimeoutMilliseconds: timeoutMilliseconds,
            LogLevel: "Information",
            Agent: new AgentDetailsConfig(
                "agent-id",
                "Test Agent",
                "Test description",
                "blueprint-id",
                "tenant-id"));

    private static TelemetryEvent Event() => new(
        EventId: "event-1",
        SessionId: "session-1",
        ConversationId: "conversation-1",
        Channel: "teams",
        UserInput: "hello",
        Output: "hi",
        Model: "gpt-4.1",
        ProviderName: "azure-openai",
        Endpoint: new InferenceEndpoint(
            "example.openai.azure.com",
            443),
        Caller: new TelemetryCaller(
            "user-1",
            "user@example.com",
            "Test User",
            "192.0.2.10"),
        Usage: new TokenUsage(5, 2),
        FinishReason: "stop",
        Error: null);

    private sealed class FakeTokenProvider : IAgentTokenProvider
    {
        public Func<CancellationToken, Task> RefreshHandler { get; init; } =
            _ => Task.CompletedTask;

        public int RefreshCalls { get; private set; }

        public CancellationToken LastRefreshCancellationToken { get; private set; }

        public Task<string> GetGraphAccessTokenAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult("graph-token");

        public Task RefreshObservabilityTokenAsync(
            CancellationToken cancellationToken = default)
        {
            RefreshCalls++;
            LastRefreshCancellationToken = cancellationToken;
            return RefreshHandler(cancellationToken);
        }

        public Task<string?> ResolveObservabilityTokenAsync(
            string agentId,
            string tenantId) =>
            Task.FromResult<string?>("observability-token");
    }

    private sealed class FakeTelemetryRuntime : ITelemetryRuntime
    {
        public bool FlushResult { get; init; } = true;

        public List<int> FlushTimeouts { get; } = [];

        public int DisposeCalls { get; private set; }

        public bool ForceFlush(int timeoutMilliseconds)
        {
            FlushTimeouts.Add(timeoutMilliseconds);
            return FlushResult;
        }

        public void Dispose() => DisposeCalls++;
    }
}
