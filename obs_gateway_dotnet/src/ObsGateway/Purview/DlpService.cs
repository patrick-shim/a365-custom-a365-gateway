using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using ObsGateway.Shared;

namespace ObsGateway.Purview;

public interface IDlpEvaluator
{
    bool Enabled { get; }

    Task<DlpDecision> EvaluateAsync(
        DlpEvaluation input,
        CancellationToken cancellationToken = default);
}

public sealed class DlpService : IDlpEvaluator
{
    private readonly PurviewConfig _config;
    private readonly IPurviewGraphClient _graph;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, ProtectionScopes> _scopeCache = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<ProtectionScopes>>> _inFlightScopes = new();

    public DlpService(
        PurviewConfig config,
        IPurviewGraphClient graph,
        TimeProvider? timeProvider = null)
    {
        _config = config;
        _graph = graph;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool Enabled => _config.Enabled;

    public async Task<DlpDecision> EvaluateAsync(
        DlpEvaluation input,
        CancellationToken cancellationToken = default)
    {
        if (!DlpActivities.IsSupported(input.Activity))
        {
            throw new ArgumentException(
                "activity must be one of: downloadText, uploadText",
                nameof(input));
        }

        if (!Enabled)
        {
            return DlpDecision.Create(
                true,
                input.Activity,
                "Purview DLP is disabled");
        }

        try
        {
            var scopes = await GetProtectionScopesAsync(
                input.UserId,
                force: false,
                cancellationToken).ConfigureAwait(false);
            scopes.ExecutionModes.TryGetValue(input.Activity, out var mode);
            var scopeActions = scopes.PolicyActions.TryGetValue(input.Activity, out var actions)
                ? actions
                : [];

            if (ContainsBlockAction(scopeActions))
            {
                return DlpDecision.Create(
                    false,
                    input.Activity,
                    "Purview protection scope requires blocking",
                    scopeActions);
            }

            if (mode is null)
            {
                return DlpDecision.Create(
                    true,
                    input.Activity,
                    "No Purview protection scope applies");
            }

            var decision = await ProcessContentAsync(
                input,
                scopes,
                cancellationToken).ConfigureAwait(false);
            if (decision.ProtectionScopeState == "modified")
            {
                var refreshed = await GetProtectionScopesAsync(
                    input.UserId,
                    force: true,
                    cancellationToken).ConfigureAwait(false);
                return await ProcessContentAsync(
                    input,
                    refreshed,
                    cancellationToken).ConfigureAwait(false);
            }

            return decision;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (_config.FailClosed)
        {
            if (error is PurviewDlpException)
            {
                throw;
            }

            throw new PurviewDlpException(
                $"Purview DLP evaluation failed; activity blocked: {error.Message}",
                error);
        }
        catch (Exception error)
        {
            return DlpDecision.Create(
                true,
                input.Activity,
                $"Purview evaluation failed open: {error.Message}");
        }
    }

    private async Task<ProtectionScopes> GetProtectionScopesAsync(
        string userId,
        bool force,
        CancellationToken cancellationToken)
    {
        if (!force
            && _scopeCache.TryGetValue(userId, out var cached)
            && cached.ExpiresAt > _timeProvider.GetUtcNow())
        {
            return cached;
        }

        var requestKey = $"{userId}\0{(force ? "force" : "normal")}";
        var candidate = new Lazy<Task<ProtectionScopes>>(
            // One caller disconnecting must not cancel the Graph request
            // shared by other evaluations for the same user.
            () => ComputeProtectionScopesAsync(userId, CancellationToken.None),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var lazy = _inFlightScopes.GetOrAdd(requestKey, candidate);
        if (ReferenceEquals(lazy, candidate))
        {
            _ = RemoveInFlightWhenCompleteAsync(requestKey, lazy);
        }

        return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RemoveInFlightWhenCompleteAsync(
        string requestKey,
        Lazy<Task<ProtectionScopes>> lazy)
    {
        try
        {
            await lazy.Value.ConfigureAwait(false);
        }
        catch
        {
            // Every active evaluator observes the same failure. This helper
            // only owns removal of the completed shared operation.
        }
        finally
        {
            _inFlightScopes.TryRemove(
                new KeyValuePair<string, Lazy<Task<ProtectionScopes>>>(requestKey, lazy));
        }
    }

    private async Task<ProtectionScopes> ComputeProtectionScopesAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var response = await _graph.PostJsonAsync(
            "computeProtectionScopes",
            $"/users/{Uri.EscapeDataString(userId)}/dataSecurityAndGovernance/protectionScopes/compute",
            new JsonObject
            {
                ["activities"] = $"{DlpActivities.UploadText},{DlpActivities.DownloadText}",
                ["locations"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["@odata.type"] = "microsoft.graph.policyLocationApplication",
                        ["value"] = _config.ApplicationId,
                    },
                },
                ["integratedAppMetadata"] = AppMetadata(),
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var executionModes = new Dictionary<string, string>(StringComparer.Ordinal);
        var policyActions = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        if (response.Body["value"] is JsonArray rawScopes)
        {
            foreach (var rawScope in rawScopes.OfType<JsonObject>())
            {
                var mode = NodeText(rawScope["executionMode"]) ?? string.Empty;
                var actions = rawScope["policyActions"] is JsonArray rawActions
                    ? rawActions.OfType<JsonObject>().ToArray()
                    : [];
                var activities = NodeText(rawScope["activities"]) ?? string.Empty;
                foreach (var rawActivity in activities.Split(','))
                {
                    var activity = rawActivity.Trim();
                    if (!DlpActivities.IsSupported(activity))
                    {
                        continue;
                    }

                    if (mode == "evaluateInline" || !executionModes.ContainsKey(activity))
                    {
                        executionModes[activity] = mode;
                    }

                    if (!policyActions.TryGetValue(activity, out var collected))
                    {
                        collected = [];
                        policyActions[activity] = collected;
                    }

                    collected.AddRange(actions);
                }
            }
        }

        var result = new ProtectionScopes(
            response.ETag,
            _timeProvider.GetUtcNow() + _config.ScopeCacheDuration,
            executionModes,
            policyActions.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<JsonObject>)pair.Value,
                StringComparer.Ordinal));
        _scopeCache[userId] = result;
        return result;
    }

    private async Task<DlpDecision> ProcessContentAsync(
        DlpEvaluation input,
        ProtectionScopes scopes,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow()
            .UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var headers = scopes.ETag is null
            ? null
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["If-None-Match"] = scopes.ETag,
            };
        var response = await _graph.PostJsonAsync(
            "processContent",
            $"/users/{Uri.EscapeDataString(input.UserId)}/dataSecurityAndGovernance/processContent",
            new JsonObject
            {
                ["contentToProcess"] = new JsonObject
                {
                    ["contentEntries"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["@odata.type"] = "microsoft.graph.processConversationMetadata",
                            ["identifier"] = Guid.NewGuid().ToString(),
                            ["content"] = new JsonObject
                            {
                                ["@odata.type"] = "microsoft.graph.textContent",
                                ["data"] = input.Content,
                            },
                            ["name"] = $"{_config.AppName} {input.Activity}",
                            ["correlationId"] = input.ConversationId,
                            ["sequenceNumber"] = input.SequenceNumber,
                            ["isTruncated"] = false,
                            ["createdDateTime"] = now,
                            ["modifiedDateTime"] = now,
                        },
                    },
                    ["activityMetadata"] = new JsonObject
                    {
                        ["activity"] = input.Activity,
                    },
                    ["deviceMetadata"] = new JsonObject
                    {
                        ["deviceType"] = "Unmanaged",
                        ["operatingSystemSpecifications"] = new JsonObject
                        {
                            ["operatingSystemPlatform"] = OperatingSystemPlatform(),
                            ["operatingSystemVersion"] = Environment.OSVersion.VersionString,
                        },
                        ["ipAddress"] = input.ClientIp,
                    },
                    ["protectedAppMetadata"] = ProtectedAppMetadata(),
                    ["integratedAppMetadata"] = AppMetadata(),
                },
            },
            headers,
            cancellationToken).ConfigureAwait(false);

        scopes.ExecutionModes.TryGetValue(input.Activity, out var mode);
        if (response.StatusCode is 202 or 204 && mode == "evaluateInline")
        {
            throw new PurviewDlpException(
                "Purview returned no inline policy decision; activity blocked");
        }

        var actions = response.Body["policyActions"] is JsonArray rawActions
            ? rawActions.OfType<JsonObject>().ToArray()
            : [];
        var blocked = ContainsBlockAction(actions);
        var state = StringValue(response.Body["protectionScopeState"]);
        return DlpDecision.Create(
            !blocked,
            input.Activity,
            blocked
                ? "Purview policy requires blocking"
                : "Purview policy evaluation allowed the activity",
            actions,
            state);
    }

    private JsonObject AppMetadata() => new()
    {
        ["name"] = _config.AppName,
        ["version"] = _config.AppVersion,
    };

    private JsonObject ProtectedAppMetadata() => new()
    {
        ["name"] = _config.AppName,
        ["version"] = _config.AppVersion,
        ["applicationLocation"] = new JsonObject
        {
            ["@odata.type"] = "microsoft.graph.policyLocationApplication",
            ["value"] = _config.ApplicationId,
        },
    };

    private static bool ContainsBlockAction(IEnumerable<JsonObject> actions) =>
        actions.Any(action =>
            string.Equals(
                NodeText(action["action"]),
                "restrictAccess",
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                NodeText(action["restrictionAction"]),
                "block",
                StringComparison.OrdinalIgnoreCase));

    private static string? NodeText(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        return node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : node.ToJsonString();
    }

    private static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static string OperatingSystemPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return "Darwin";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return "Windows_NT";
        }

        return RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "Linux" : "Unknown";
    }
}
