using System.Text.Json;
using ObsGateway.Shared;

namespace ObsGateway.Telemetry;

public sealed record TelemetryCaller(
    string UserId,
    string? Email,
    string? Name,
    string ClientIp);

public sealed record InferenceEndpoint(string Hostname, int Port);

public sealed record TokenUsage(int? InputTokens, int? OutputTokens);

public sealed record TelemetryError(string ErrorType, string Message);

/// <summary>
/// Validated representation of the agent-to-gateway telemetry contract.
/// </summary>
public sealed record TelemetryEvent(
    string EventId,
    string SessionId,
    string ConversationId,
    string Channel,
    string UserInput,
    string Output,
    string Model,
    string ProviderName,
    InferenceEndpoint Endpoint,
    TelemetryCaller Caller,
    TokenUsage Usage,
    string? FinishReason,
    TelemetryError? Error)
{
    public const string SchemaVersion = "1.0";

    public static TelemetryEvent Parse(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw new TelemetryEventValidationException(
                "request body must be a JSON object");
        }

        var schemaVersion = Property(payload, "schema_version");
        if (schemaVersion.ValueKind != JsonValueKind.String ||
            schemaVersion.GetString() != SchemaVersion)
        {
            throw new TelemetryEventValidationException(
                $"schema_version must be '{SchemaVersion}'");
        }

        var outputValue = Property(payload, "output");
        var output = outputValue.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => string.Empty,
            JsonValueKind.String => outputValue.GetString()!,
            _ => throw new TelemetryEventValidationException(
                "output must be a string"),
        };

        return new TelemetryEvent(
            EventId: RequiredString(payload, "event_id"),
            SessionId: RequiredString(payload, "session_id"),
            ConversationId: RequiredString(payload, "conversation_id"),
            Channel: ScalarStringOrDefault(
                Property(payload, "channel"),
                "console"),
            UserInput: RequiredString(payload, "input"),
            Output: output,
            Model: RequiredString(payload, "model"),
            ProviderName: RequiredString(payload, "provider_name"),
            Endpoint: ParseEndpoint(Property(payload, "inference_endpoint")),
            Caller: ParseCaller(Property(payload, "caller")),
            Usage: ParseUsage(Property(payload, "usage")),
            FinishReason: OptionalString(
                Property(payload, "finish_reason"),
                "finish_reason"),
            Error: ParseError(Property(payload, "error")));
    }

    private static TelemetryCaller ParseCaller(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new TelemetryEventValidationException(
                "caller must be an object");
        }

        return new TelemetryCaller(
            UserId: RequiredString(value, "id"),
            Email: OptionalString(Property(value, "email"), "caller.email"),
            Name: OptionalString(Property(value, "name"), "caller.name"),
            ClientIp: ScalarStringOrDefault(
                Property(value, "client_ip"),
                "127.0.0.1"));
    }

    private static InferenceEndpoint ParseEndpoint(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new TelemetryEventValidationException(
                "inference_endpoint must be an object");
        }

        var portValue = Property(value, "port");
        if (portValue.ValueKind != JsonValueKind.Number ||
            !portValue.TryGetInt32(out var port))
        {
            throw new TelemetryEventValidationException(
                "inference_endpoint.port must be an integer");
        }

        if (port is < 1 or > 65_535)
        {
            throw new TelemetryEventValidationException(
                "inference_endpoint.port must be between 1 and 65535");
        }

        return new InferenceEndpoint(
            RequiredString(value, "hostname"),
            port);
    }

    private static TokenUsage ParseUsage(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return new TokenUsage(null, null);
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new TelemetryEventValidationException(
                "usage must be an object");
        }

        return new TokenUsage(
            OptionalTokenCount(
                Property(value, "input_tokens"),
                "usage.input_tokens"),
            OptionalTokenCount(
                Property(value, "output_tokens"),
                "usage.output_tokens"));
    }

    private static TelemetryError? ParseError(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new TelemetryEventValidationException(
                "error must be an object or null");
        }

        return new TelemetryError(
            ErrorType: ScalarStringOrDefault(
                Property(value, "type"),
                "AgentError"),
            Message: RequiredString(value, "message"));
    }

    private static int? OptionalTokenCount(JsonElement value, string name)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var count) ||
            count < 0)
        {
            throw new TelemetryEventValidationException(
                $"{name} must be a non-negative integer or null");
        }

        return count;
    }

    private static string RequiredString(JsonElement data, string name)
    {
        var value = Property(data, name);
        if (value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new TelemetryEventValidationException(
                $"{name} must be a non-empty string");
        }

        return value.GetString()!;
    }

    private static string? OptionalString(JsonElement value, string name)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new TelemetryEventValidationException(
                $"{name} must be a string or null");
        }

        return value.GetString();
    }

    private static string ScalarStringOrDefault(
        JsonElement value,
        string defaultValue)
    {
        if (value.ValueKind is JsonValueKind.Undefined or
            JsonValueKind.Null or
            JsonValueKind.False)
        {
            return defaultValue;
        }

        var text = value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : value.ToString();
        return string.IsNullOrEmpty(text) || text == "0" ? defaultValue : text;
    }

    private static JsonElement Property(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) ? value : default;
}

public sealed class TelemetryEventValidationException : ValidationException
{
    public TelemetryEventValidationException(string message)
        : base(message)
    {
    }
}
