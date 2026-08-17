using System.Text.Json;
using System.Text.Json.Nodes;
using ObsGateway.Shared;
using ObsGateway.Telemetry;

namespace ObsGateway.Tests;

public sealed class TelemetryEventTests
{
    [Fact]
    public void Parse_ReadsTheCompleteWireContract()
    {
        var telemetryEvent = Parse(ValidPayload());

        Assert.Equal("event-1", telemetryEvent.EventId);
        Assert.Equal("session-1", telemetryEvent.SessionId);
        Assert.Equal("conversation-1", telemetryEvent.ConversationId);
        Assert.Equal("teams", telemetryEvent.Channel);
        Assert.Equal("hello", telemetryEvent.UserInput);
        Assert.Equal("hi", telemetryEvent.Output);
        Assert.Equal("gpt-4.1", telemetryEvent.Model);
        Assert.Equal("azure-openai", telemetryEvent.ProviderName);
        Assert.Equal(
            new InferenceEndpoint("example.openai.azure.com", 443),
            telemetryEvent.Endpoint);
        Assert.Equal(
            new TelemetryCaller(
                "user-1",
                "user@example.com",
                "Test User",
                "192.0.2.10"),
            telemetryEvent.Caller);
        Assert.Equal(new TokenUsage(5, 2), telemetryEvent.Usage);
        Assert.Equal("stop", telemetryEvent.FinishReason);
        Assert.Equal(
            new TelemetryError("ProviderError", "model unavailable"),
            telemetryEvent.Error);
    }

    [Fact]
    public void Parse_AppliesOptionalFieldDefaults()
    {
        var payload = ValidPayload();
        payload.Remove("channel");
        payload.Remove("output");
        payload.Remove("usage");
        payload.Remove("finish_reason");
        payload.Remove("error");
        var caller = payload["caller"]!.AsObject();
        caller.Remove("email");
        caller.Remove("name");
        caller.Remove("client_ip");

        var telemetryEvent = Parse(payload);

        Assert.Equal("console", telemetryEvent.Channel);
        Assert.Equal(string.Empty, telemetryEvent.Output);
        Assert.Equal(new TokenUsage(null, null), telemetryEvent.Usage);
        Assert.Null(telemetryEvent.FinishReason);
        Assert.Null(telemetryEvent.Error);
        Assert.Null(telemetryEvent.Caller.Email);
        Assert.Null(telemetryEvent.Caller.Name);
        Assert.Equal("127.0.0.1", telemetryEvent.Caller.ClientIp);
    }

    [Fact]
    public void Parse_AcceptsExplicitNullsForNullableAndDefaultedFields()
    {
        var payload = ValidPayload();
        payload["output"] = null;
        payload["usage"] = null;
        payload["finish_reason"] = null;
        payload["error"] = null;
        var caller = payload["caller"]!.AsObject();
        caller["email"] = null;
        caller["name"] = null;
        caller["client_ip"] = null;

        var telemetryEvent = Parse(payload);

        Assert.Equal(string.Empty, telemetryEvent.Output);
        Assert.Equal(new TokenUsage(null, null), telemetryEvent.Usage);
        Assert.Null(telemetryEvent.FinishReason);
        Assert.Null(telemetryEvent.Error);
        Assert.Equal("127.0.0.1", telemetryEvent.Caller.ClientIp);
    }

    [Fact]
    public void Parse_RejectsNonObjectPayloadAsSharedValidationException()
    {
        using var document = JsonDocument.Parse("[]");

        var error = Assert.ThrowsAny<ValidationException>(
            () => TelemetryEvent.Parse(document.RootElement));

        Assert.IsType<TelemetryEventValidationException>(error);
        Assert.Equal("request body must be a JSON object", error.Message);
    }

    [Fact]
    public void Parse_RejectsUnsupportedSchemaVersion()
    {
        var payload = ValidPayload();
        payload["schema_version"] = "2.0";

        AssertValidationError(
            payload,
            "schema_version must be '1.0'");
    }

    [Theory]
    [InlineData("event_id")]
    [InlineData("session_id")]
    [InlineData("conversation_id")]
    [InlineData("input")]
    [InlineData("model")]
    [InlineData("provider_name")]
    public void Parse_RejectsBlankRequiredStrings(string propertyName)
    {
        var payload = ValidPayload();
        payload[propertyName] = "  ";

        AssertValidationError(
            payload,
            $"{propertyName} must be a non-empty string");
    }

    [Theory]
    [InlineData("0", "inference_endpoint.port must be between 1 and 65535")]
    [InlineData("65536", "inference_endpoint.port must be between 1 and 65535")]
    [InlineData("1.5", "inference_endpoint.port must be an integer")]
    [InlineData("true", "inference_endpoint.port must be an integer")]
    [InlineData("\"443\"", "inference_endpoint.port must be an integer")]
    public void Parse_RejectsInvalidEndpointPorts(
        string rawPort,
        string expectedMessage)
    {
        var payload = ValidPayload();
        payload["inference_endpoint"]!["port"] = JsonNode.Parse(rawPort);

        AssertValidationError(payload, expectedMessage);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("true")]
    [InlineData("\"5\"")]
    public void Parse_RejectsInvalidTokenCounts(string rawCount)
    {
        var payload = ValidPayload();
        payload["usage"]!["input_tokens"] = JsonNode.Parse(rawCount);

        AssertValidationError(
            payload,
            "usage.input_tokens must be a non-negative integer or null");
    }

    [Fact]
    public void Parse_RejectsMalformedNestedValues()
    {
        var payload = ValidPayload();
        payload["caller"] = "user-1";
        AssertValidationError(payload, "caller must be an object");

        payload = ValidPayload();
        payload["inference_endpoint"] = null;
        AssertValidationError(
            payload,
            "inference_endpoint must be an object");

        payload = ValidPayload();
        payload["usage"] = new JsonArray();
        AssertValidationError(payload, "usage must be an object");

        payload = ValidPayload();
        payload["error"] = "failed";
        AssertValidationError(payload, "error must be an object or null");

        payload = ValidPayload();
        payload["finish_reason"] = 1;
        AssertValidationError(
            payload,
            "finish_reason must be a string or null");
    }

    private static TelemetryEvent Parse(JsonObject payload) =>
        TelemetryEvent.Parse(JsonSerializer.SerializeToElement(payload));

    private static void AssertValidationError(
        JsonObject payload,
        string expectedMessage)
    {
        var error = Assert.ThrowsAny<ValidationException>(() => Parse(payload));
        Assert.Equal(expectedMessage, error.Message);
    }

    private static JsonObject ValidPayload() => new()
    {
        ["schema_version"] = "1.0",
        ["event_id"] = "event-1",
        ["session_id"] = "session-1",
        ["conversation_id"] = "conversation-1",
        ["channel"] = "teams",
        ["input"] = "hello",
        ["output"] = "hi",
        ["model"] = "gpt-4.1",
        ["provider_name"] = "azure-openai",
        ["inference_endpoint"] = new JsonObject
        {
            ["hostname"] = "example.openai.azure.com",
            ["port"] = 443,
        },
        ["caller"] = new JsonObject
        {
            ["id"] = "user-1",
            ["email"] = "user@example.com",
            ["name"] = "Test User",
            ["client_ip"] = "192.0.2.10",
        },
        ["usage"] = new JsonObject
        {
            ["input_tokens"] = 5,
            ["output_tokens"] = 2,
        },
        ["finish_reason"] = "stop",
        ["error"] = new JsonObject
        {
            ["type"] = "ProviderError",
            ["message"] = "model unavailable",
        },
    };
}
