using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ObsGateway.Http;
using ObsGateway.Purview;
using ObsGateway.Shared;
using ObsGateway.Telemetry;

namespace ObsGateway.Tests;

public sealed class GatewayHttpTests
{
    [Fact]
    public async Task Health_IsPublicAndReportsDlpState()
    {
        var dlp = new FakeDlp(enabled: true);
        var exporter = new FakeExporter();
        var server = CreateServer(dlp, exporter, apiKey: "gateway-secret");
        var context = CreateContext(HttpMethods.Get, "/health");

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal("ok", payload["status"]!.GetValue<string>());
        Assert.True(payload["purview_dlp_enabled"]!.GetValue<bool>());
        Assert.Empty(dlp.Evaluations);
        Assert.Empty(exporter.Events);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer wrong-secret")]
    [InlineData("bearer gateway-secret")]
    [InlineData("Bearer gateway-secret ")]
    public async Task ProtectedEndpoints_RequireExactBearerSecret(
        string? authorization)
    {
        var exporter = new FakeExporter();
        var server = CreateServer(
            new FakeDlp(),
            exporter,
            apiKey: "gateway-secret");
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/telemetry",
            ValidTelemetryPayload(),
            authorization: authorization);

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal("unauthorized", payload["error"]!.GetValue<string>());
        Assert.Empty(exporter.Events);
    }

    [Fact]
    public async Task Telemetry_ReturnsAcceptedAfterExport()
    {
        var exporter = new FakeExporter();
        var server = CreateServer(
            new FakeDlp(),
            exporter,
            apiKey: "gateway-secret");
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/telemetry",
            ValidTelemetryPayload(),
            contentType: "application/json; charset=utf-8",
            authorization: "Bearer gateway-secret");

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal("exported", payload["status"]!.GetValue<string>());
        Assert.Equal("event-1", payload["event_id"]!.GetValue<string>());
        var telemetryEvent = Assert.Single(exporter.Events);
        Assert.Equal("event-1", telemetryEvent.EventId);
        Assert.Equal("hello", telemetryEvent.UserInput);
        Assert.Equal("user-1", telemetryEvent.Caller.UserId);
    }

    [Fact]
    public async Task Dlp_SerializesTheCompleteDecisionContract()
    {
        var action = new JsonObject
        {
            ["action"] = "restrictAccess",
            ["restrictionAction"] = "block",
        };
        var dlp = new FakeDlp(handler: (input, _) => Task.FromResult(
            new DlpDecision(
                Allowed: false,
                Activity: input.Activity,
                PolicyActions: [action],
                ProtectionScopeState: "notModified",
                Reason: "Purview policy requires blocking")));
        var server = CreateServer(dlp, new FakeExporter());
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            ValidDlpPayload());

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.False(payload["allowed"]!.GetValue<bool>());
        Assert.True(payload["blocked"]!.GetValue<bool>());
        Assert.Equal("uploadText", payload["activity"]!.GetValue<string>());
        Assert.Equal(
            "restrictAccess",
            payload["policy_actions"]![0]!["action"]!.GetValue<string>());
        Assert.Equal(
            "block",
            payload["policy_actions"]![0]!["restrictionAction"]!.GetValue<string>());
        Assert.Equal(
            "notModified",
            payload["protection_scope_state"]!.GetValue<string>());
        Assert.Equal(
            "Purview policy requires blocking",
            payload["reason"]!.GetValue<string>());
        Assert.Single(dlp.Evaluations);
    }

    [Fact]
    public async Task Dlp_InvalidRequestReturnsBadRequest()
    {
        var dlp = new FakeDlp();
        var server = CreateServer(dlp, new FakeExporter());
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            """{"sequence_number":-1}""");

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal(
            "sequence_number must be a non-negative integer",
            payload["error"]!.GetValue<string>());
        Assert.Empty(dlp.Evaluations);
    }

    [Theory]
    [InlineData("GET", "/v1/telemetry")]
    [InlineData("PUT", "/health")]
    [InlineData("POST", "/missing")]
    [InlineData("GET", "/missing")]
    [InlineData("POST", "/v1/telemetry/")]
    public async Task UnknownMethodOrPathReturnsNotFound(
        string method,
        string path)
    {
        var server = CreateServer(new FakeDlp(), new FakeExporter());
        var context = CreateContext(method, path);

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal("not found", payload["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task RoutingIgnoresTheQueryString()
    {
        var server = CreateServer(new FakeDlp(enabled: false), new FakeExporter());
        var context = CreateContext(HttpMethods.Get, "/health");
        context.Request.QueryString = new QueryString("?probe=ready");

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.False(payload["purview_dlp_enabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ResponseEchoesRequestIdAndSetsServerHeader()
    {
        var server = CreateServer(new FakeDlp(), new FakeExporter());
        var context = CreateContext(HttpMethods.Get, "/health");
        context.Request.Headers["Client-Request-Id"] = "client-request-42";

        await server.HandleAsync(context);

        Assert.Equal(
            "client-request-42",
            context.Response.Headers["Client-Request-Id"].ToString());
        Assert.Equal(
            "A365ObservabilityGateway/1.0",
            context.Response.Headers.Server.ToString());
        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Equal(context.Response.Body.Length, context.Response.ContentLength);
    }

    [Fact]
    public async Task ResponseGeneratesRequestIdWhenHeaderIsMissing()
    {
        var server = CreateServer(new FakeDlp(), new FakeExporter());
        var context = CreateContext(HttpMethods.Get, "/health");

        await server.HandleAsync(context);

        Assert.True(Guid.TryParse(
            context.Response.Headers["Client-Request-Id"].ToString(),
            out _));
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("Application/JSON")]
    [InlineData("")]
    public async Task JsonPostRejectsInvalidContentType(string contentType)
    {
        var server = CreateServer(new FakeDlp(), new FakeExporter());
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            ValidDlpPayload(),
            contentType: contentType);

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal(
            "Content-Type must be application/json",
            payload["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task JsonPostRejectsMissingContentLength()
    {
        var server = CreateServer(new FakeDlp(), new FakeExporter());
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            ValidDlpPayload(),
            includeContentLength: false);

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal(
            "request body must be between 1 and 1048576 bytes",
            payload["error"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public async Task JsonPostRejectsInvalidDeclaredLength(long declaredLength)
    {
        var server = CreateServer(
            new FakeDlp(),
            new FakeExporter(),
            maxRequestBytes: 64);
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            ValidDlpPayload(),
            declaredContentLength: declaredLength);

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal(
            "request body must be between 1 and 64 bytes",
            payload["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task JsonPostRejectsStreamThatExceedsMaximum()
    {
        var body = ValidDlpPayload();
        var maxRequestBytes = Encoding.UTF8.GetByteCount(body) - 1;
        var server = CreateServer(
            new FakeDlp(),
            new FakeExporter(),
            maxRequestBytes: maxRequestBytes);
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            body,
            declaredContentLength: 1);

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal(
            $"request body must be between 1 and {maxRequestBytes} bytes",
            payload["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task JsonPostAcceptsBodyAtConfiguredMaximum()
    {
        var body = ValidDlpPayload();
        var bodyLength = Encoding.UTF8.GetByteCount(body);
        var dlp = new FakeDlp();
        var server = CreateServer(
            dlp,
            new FakeExporter(),
            maxRequestBytes: bodyLength);
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            body);

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Single(dlp.Evaluations);
    }

    [Fact]
    public async Task DlpPurviewFailureReturnsSanitizedBadGatewayBlock()
    {
        var dlp = new FakeDlp(handler: (_, _) =>
            throw new PurviewDlpException("sensitive internal Graph detail"));
        var server = CreateServer(dlp, new FakeExporter());
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            ValidDlpPayload());

        await server.HandleAsync(context);

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal(
            "Purview DLP evaluation failed; activity blocked",
            payload["error"]!.GetValue<string>());
        Assert.True(payload["blocked"]!.GetValue<bool>());
        Assert.DoesNotContain(
            "sensitive",
            payload.ToJsonString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnexpectedDlpFailureReturnsInternalServerErrorAndBlocks()
    {
        var dlp = new FakeDlp(handler: (_, _) =>
            throw new InvalidOperationException("unexpected evaluation failure"));
        var server = CreateServer(dlp, new FakeExporter());
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            ValidDlpPayload());

        await server.HandleAsync(context);

        Assert.Equal(
            StatusCodes.Status500InternalServerError,
            context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal(
            "unexpected evaluation failure",
            payload["error"]!.GetValue<string>());
        Assert.True(payload["blocked"]!.GetValue<bool>());
    }

    [Fact]
    public async Task UnexpectedTelemetryFailureReturnsInternalServerError()
    {
        var exporter = new FakeExporter((_, _) =>
            throw new InvalidOperationException("export unavailable"));
        var server = CreateServer(new FakeDlp(), exporter);
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/telemetry",
            ValidTelemetryPayload());

        await server.HandleAsync(context);

        Assert.Equal(
            StatusCodes.Status500InternalServerError,
            context.Response.StatusCode);
        var payload = await ReadResponseAsync(context);
        Assert.Equal("export unavailable", payload["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task CanceledTelemetryRequestDoesNotWriteAnErrorResponse()
    {
        var exporter = new FakeExporter((_, cancellationToken) =>
            Task.FromCanceled<string>(cancellationToken));
        var server = CreateServer(new FakeDlp(), exporter);
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/telemetry",
            ValidTelemetryPayload());
        using var cancellation = new CancellationTokenSource();
        context.RequestAborted = cancellation.Token;
        cancellation.Cancel();

        await server.HandleAsync(context);

        Assert.Equal(0, context.Response.Body.Length);
    }

    [Fact]
    public async Task CanceledDlpRequestDoesNotWriteAnErrorResponse()
    {
        var dlp = new FakeDlp(handler: (_, cancellationToken) =>
            Task.FromCanceled<DlpDecision>(cancellationToken));
        var server = CreateServer(dlp, new FakeExporter());
        var context = CreateContext(
            HttpMethods.Post,
            "/v1/dlp/evaluate",
            ValidDlpPayload());
        using var cancellation = new CancellationTokenSource();
        context.RequestAborted = cancellation.Token;
        cancellation.Cancel();

        await server.HandleAsync(context);

        Assert.Equal(0, context.Response.Body.Length);
    }

    private static GatewayServer CreateServer(
        FakeDlp dlp,
        FakeExporter exporter,
        string? apiKey = null,
        long maxRequestBytes = 1_048_576) =>
        new(
            CreateConfig(apiKey, maxRequestBytes),
            dlp,
            exporter,
            NullLogger<GatewayServer>.Instance);

    private static AppConfig CreateConfig(
        string? apiKey,
        long maxRequestBytes) =>
        new(
            new ServerConfig("127.0.0.1", 4318, apiKey, maxRequestBytes),
            new PurviewConfig(
                "app-id",
                "Test Gateway",
                "1.0",
                "https://graph.microsoft.com/v1.0",
                TimeSpan.FromSeconds(1),
                TimeSpan.FromHours(1),
                Enabled: true,
                FailClosed: true),
            new ObservabilityConfig(
                Enabled: false,
                RemoteExportEnabled: false,
                ConsoleEnabled: false,
                UseS2SEndpoint: true,
                ExporterTimeoutMilliseconds: 30_000,
                LogLevel: "Information",
                Agent: new AgentDetailsConfig(
                    "agent-id",
                    "Test Agent",
                    "Test description",
                    "blueprint-id",
                    "tenant-id")));

    private static DefaultHttpContext CreateContext(
        string method,
        string path,
        string? body = null,
        string? contentType = null,
        string? authorization = null,
        bool includeContentLength = true,
        long? declaredContentLength = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentType = contentType ?? "application/json";
            if (includeContentLength)
            {
                context.Request.ContentLength = declaredContentLength ?? bytes.Length;
            }
        }
        else
        {
            if (contentType is not null)
            {
                context.Request.ContentType = contentType;
            }

            if (includeContentLength && declaredContentLength is not null)
            {
                context.Request.ContentLength = declaredContentLength;
            }
        }

        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization;
        }

        return context;
    }

    private static async Task<JsonObject> ReadResponseAsync(
        DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(
            context.Response.Body,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        return Assert.IsType<JsonObject>(JsonNode.Parse(body));
    }

    private static string ValidDlpPayload() =>
        """
        {
          "user_id": "user-1",
          "content": "synthetic content",
          "activity": "uploadText",
          "conversation_id": "conversation-1",
          "sequence_number": 0,
          "client_ip": "127.0.0.1"
        }
        """;

    private static string ValidTelemetryPayload() =>
        """
        {
          "schema_version": "1.0",
          "event_id": "event-1",
          "session_id": "session-1",
          "conversation_id": "conversation-1",
          "channel": "console",
          "input": "hello",
          "output": "hi",
          "model": "gpt-4.1",
          "provider_name": "azure-openai",
          "inference_endpoint": {
            "hostname": "example.openai.azure.com",
            "port": 443
          },
          "caller": {
            "id": "user-1",
            "client_ip": "127.0.0.1"
          },
          "usage": {
            "input_tokens": 5,
            "output_tokens": 2
          },
          "finish_reason": "stop"
        }
        """;

    private sealed class FakeDlp(
        bool enabled = true,
        Func<DlpEvaluation, CancellationToken, Task<DlpDecision>>? handler = null)
        : IDlpEvaluator
    {
        private readonly Func<DlpEvaluation, CancellationToken, Task<DlpDecision>>
            _handler = handler ?? ((input, _) => Task.FromResult(
                DlpDecision.Create(
                    true,
                    input.Activity,
                    "Purview policy evaluation allowed the activity")));

        public bool Enabled { get; } = enabled;
        public List<DlpEvaluation> Evaluations { get; } = [];

        public Task<DlpDecision> EvaluateAsync(
            DlpEvaluation input,
            CancellationToken cancellationToken = default)
        {
            Evaluations.Add(input);
            return _handler(input, cancellationToken);
        }
    }

    private sealed class FakeExporter(
        Func<TelemetryEvent, CancellationToken, Task<string>>? handler = null)
        : ITelemetryExporter
    {
        private readonly Func<TelemetryEvent, CancellationToken, Task<string>>
            _handler = handler ?? ((telemetryEvent, _) =>
                Task.FromResult(telemetryEvent.EventId));

        public List<TelemetryEvent> Events { get; } = [];

        public Task<string> ExportAsync(
            TelemetryEvent telemetryEvent,
            CancellationToken cancellationToken = default)
        {
            Events.Add(telemetryEvent);
            return _handler(telemetryEvent, cancellationToken);
        }

        public bool ForceFlush(int timeoutMilliseconds = 30_000) => true;
    }
}
