using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ObsGateway.Shared;

namespace ObsGateway.Purview;

public static class DlpActivities
{
    public const string UploadText = "uploadText";
    public const string DownloadText = "downloadText";

    public static bool IsSupported(string value) =>
        value is UploadText or DownloadText;
}

public sealed record DlpEvaluation(
    string UserId,
    string Content,
    string Activity,
    string ConversationId,
    long SequenceNumber,
    string ClientIp)
{
    public static DlpEvaluation Parse(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationException("request body must be a JSON object");
        }

        if (!payload.TryGetProperty("sequence_number", out var sequenceElement)
            || sequenceElement.ValueKind != JsonValueKind.Number
            || !sequenceElement.TryGetInt64(out var sequenceNumber)
            || sequenceNumber < 0)
        {
            throw new ValidationException("sequence_number must be a non-negative integer");
        }

        var activity = RequiredString(payload, "activity");
        if (!DlpActivities.IsSupported(activity))
        {
            throw new ValidationException(
                "activity must be one of: downloadText, uploadText");
        }

        return new DlpEvaluation(
            RequiredString(payload, "user_id"),
            RequiredString(payload, "content"),
            activity,
            RequiredString(payload, "conversation_id"),
            sequenceNumber,
            DefaultedString(payload, "client_ip", "127.0.0.1"));
    }

    private static string RequiredString(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var element)
            || element.ValueKind != JsonValueKind.String)
        {
            throw new ValidationException($"{name} must be a non-empty string");
        }

        var value = element.GetString()!;
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ValidationException($"{name} must be a non-empty string");
        }

        return value;
    }

    private static string DefaultedString(
        JsonElement payload,
        string name,
        string defaultValue)
    {
        if (!payload.TryGetProperty(name, out var element)
            || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False
            || (element.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(element.GetString()))
            || (element.ValueKind == JsonValueKind.Number
                && element.TryGetDouble(out var number)
                && number == 0))
        {
            return defaultValue;
        }

        return element.ValueKind == JsonValueKind.String
            ? element.GetString()!
            : element.ValueKind == JsonValueKind.True
                ? bool.TrueString.ToLowerInvariant()
                : element.ValueKind == JsonValueKind.Number
                    ? element.GetRawText()
                    : element.GetRawText();
    }
}

public sealed record DlpDecision(
    bool Allowed,
    string Activity,
    IReadOnlyList<JsonObject> PolicyActions,
    string? ProtectionScopeState,
    string? Reason)
{
    public object ToResponse() => new
    {
        allowed = Allowed,
        blocked = !Allowed,
        activity = Activity,
        policy_actions = PolicyActions,
        protection_scope_state = ProtectionScopeState,
        reason = Reason,
    };

    public static DlpDecision Create(
        bool allowed,
        string activity,
        string reason,
        IReadOnlyList<JsonObject>? policyActions = null,
        string? protectionScopeState = null) =>
        new(
            allowed,
            activity,
            policyActions ?? [],
            protectionScopeState,
            reason);
}

internal sealed record ProtectionScopes(
    string? ETag,
    DateTimeOffset ExpiresAt,
    IReadOnlyDictionary<string, string> ExecutionModes,
    IReadOnlyDictionary<string, IReadOnlyList<JsonObject>> PolicyActions);
