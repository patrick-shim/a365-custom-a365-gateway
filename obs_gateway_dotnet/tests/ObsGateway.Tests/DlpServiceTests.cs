using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ObsGateway.Purview;
using ObsGateway.Shared;

namespace ObsGateway.Tests;

public sealed class DlpServiceTests
{
    [Fact]
    public async Task EvaluateAsync_BlocksImmediatelyWhenScopeRequiresIt()
    {
        var graph = new FakeGraphClient((operation, _, _, _, _) =>
        {
            Assert.Equal("computeProtectionScopes", operation);
            return Task.FromResult(InlineScope(BlockAction()));
        });
        var service = CreateService(graph);

        var decision = await service.EvaluateAsync(Evaluation());

        Assert.False(decision.Allowed);
        Assert.Equal("Purview protection scope requires blocking", decision.Reason);
        Assert.Single(decision.PolicyActions);
        Assert.Single(graph.Calls);
    }

    [Fact]
    public async Task EvaluateAsync_ReusesCachedScopeForTheSameUser()
    {
        var scopeCalls = 0;
        var processCalls = 0;
        var graph = new FakeGraphClient((operation, _, _, _, _) =>
        {
            if (operation == "computeProtectionScopes")
            {
                Interlocked.Increment(ref scopeCalls);
                return Task.FromResult(InlineScope());
            }

            Interlocked.Increment(ref processCalls);
            return Task.FromResult(AllowedContent());
        });
        var service = CreateService(graph);

        await service.EvaluateAsync(Evaluation());
        await service.EvaluateAsync(Evaluation(sequenceNumber: 1));

        Assert.Equal(1, scopeCalls);
        Assert.Equal(2, processCalls);
    }

    [Fact]
    public async Task EvaluateAsync_SharesConcurrentScopeRequest()
    {
        var scopeCalls = 0;
        var processCalls = 0;
        var scopeStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScope = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var graph = new FakeGraphClient(async (operation, _, _, _, _) =>
        {
            if (operation == "computeProtectionScopes")
            {
                Interlocked.Increment(ref scopeCalls);
                scopeStarted.TrySetResult(true);
                await releaseScope.Task;
                return InlineScope();
            }

            Interlocked.Increment(ref processCalls);
            return AllowedContent();
        });
        var service = CreateService(graph);

        var evaluations = Enumerable.Range(0, 8)
            .Select(index => service.EvaluateAsync(Evaluation(index)))
            .ToArray();
        await scopeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        releaseScope.SetResult(true);
        var decisions = await Task.WhenAll(evaluations);

        Assert.All(decisions, decision => Assert.True(decision.Allowed));
        Assert.Equal(1, scopeCalls);
        Assert.Equal(8, processCalls);
    }

    [Fact]
    public async Task EvaluateAsync_CanceledWaiterDoesNotBreakScopeSingleFlight()
    {
        var scopeCalls = 0;
        var scopeStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScope = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var graph = new FakeGraphClient(async (operation, _, _, _, _) =>
        {
            if (operation == "computeProtectionScopes")
            {
                Interlocked.Increment(ref scopeCalls);
                scopeStarted.TrySetResult(true);
                await releaseScope.Task;
                return InlineScope();
            }

            return AllowedContent();
        });
        var service = CreateService(graph);
        using var cancellation = new CancellationTokenSource();

        var canceledEvaluation = service.EvaluateAsync(
            Evaluation(),
            cancellation.Token);
        await scopeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => canceledEvaluation);

        var survivingEvaluation = service.EvaluateAsync(Evaluation(1));
        releaseScope.SetResult(true);
        var decision = await survivingEvaluation;

        Assert.True(decision.Allowed);
        Assert.Equal(1, scopeCalls);
    }

    [Fact]
    public async Task EvaluateAsync_RefreshesModifiedScopesExactlyOnce()
    {
        var scopeCalls = 0;
        var processCalls = 0;
        var graph = new FakeGraphClient((operation, _, _, _, _) =>
        {
            if (operation == "computeProtectionScopes")
            {
                var version = Interlocked.Increment(ref scopeCalls);
                return Task.FromResult(InlineScope(etag: $"\"v{version}\""));
            }

            var call = Interlocked.Increment(ref processCalls);
            return Task.FromResult(AllowedContent(
                protectionScopeState: call == 1 ? "modified" : "notModified"));
        });
        var service = CreateService(graph);

        var decision = await service.EvaluateAsync(Evaluation());

        Assert.True(decision.Allowed);
        Assert.Equal("notModified", decision.ProtectionScopeState);
        Assert.Equal(2, scopeCalls);
        Assert.Equal(2, processCalls);
        var processRequests = graph.Calls
            .Where(call => call.Operation == "processContent")
            .ToArray();
        Assert.Equal("\"v1\"", processRequests[0].Headers?["If-None-Match"]);
        Assert.Equal("\"v2\"", processRequests[1].Headers?["If-None-Match"]);
    }

    [Fact]
    public async Task EvaluateAsync_FailsClosed()
    {
        var graph = new FakeGraphClient((_, _, _, _, _) =>
            throw new InvalidOperationException("network unavailable"));
        var service = CreateService(graph, failClosed: true);

        var error = await Assert.ThrowsAsync<PurviewDlpException>(
            () => service.EvaluateAsync(Evaluation()));

        Assert.Contains("activity blocked", error.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(error.InnerException);
    }

    [Fact]
    public async Task EvaluateAsync_FailsOpenWhenConfigured()
    {
        var graph = new FakeGraphClient((_, _, _, _, _) =>
            throw new InvalidOperationException("network unavailable"));
        var service = CreateService(graph, failClosed: false);

        var decision = await service.EvaluateAsync(Evaluation());

        Assert.True(decision.Allowed);
        Assert.Contains("failed open", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("network unavailable", decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(202)]
    [InlineData(204)]
    public async Task EvaluateAsync_BlocksMissingInlineDecision(int statusCode)
    {
        var graph = new FakeGraphClient((operation, _, _, _, _) =>
            Task.FromResult(operation == "computeProtectionScopes"
                ? InlineScope()
                : new GraphResponse(new JsonObject(), null, statusCode)));
        var service = CreateService(graph);

        var error = await Assert.ThrowsAsync<PurviewDlpException>(
            () => service.EvaluateAsync(Evaluation()));

        Assert.Equal(
            "Purview returned no inline policy decision; activity blocked",
            error.Message);
    }

    private static DlpService CreateService(
        IPurviewGraphClient graph,
        bool failClosed = true) =>
        new(
            new PurviewConfig(
                "blueprint-app-id",
                "Test Gateway",
                "1.0",
                "https://graph.microsoft.com/v1.0",
                TimeSpan.FromSeconds(1),
                TimeSpan.FromHours(1),
                Enabled: true,
                FailClosed: failClosed),
            graph);

    private static DlpEvaluation Evaluation(long sequenceNumber = 0) =>
        new(
            "user@example.com",
            "synthetic content",
            DlpActivities.UploadText,
            "conversation-1",
            sequenceNumber,
            "127.0.0.1");

    private static GraphResponse InlineScope(
        JsonObject? action = null,
        string? etag = null)
    {
        var actions = new JsonArray();
        if (action is not null)
        {
            actions.Add(action);
        }

        return new GraphResponse(
            new JsonObject
            {
                ["value"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["activities"] = "uploadText,downloadText",
                        ["executionMode"] = "evaluateInline",
                        ["policyActions"] = actions,
                    },
                },
            },
            etag,
            200);
    }

    private static GraphResponse AllowedContent(string? protectionScopeState = null) =>
        new(
            new JsonObject
            {
                ["policyActions"] = new JsonArray(),
                ["protectionScopeState"] = protectionScopeState,
            },
            null,
            200);

    private static JsonObject BlockAction() => new()
    {
        ["action"] = "restrictAccess",
        ["restrictionAction"] = "block",
    };

    private sealed record GraphCall(
        string Operation,
        string Path,
        JsonObject Body,
        IReadOnlyDictionary<string, string>? Headers);

    private sealed class FakeGraphClient(
        Func<
            string,
            string,
            JsonObject,
            IReadOnlyDictionary<string, string>?,
            CancellationToken,
            Task<GraphResponse>> handler)
        : IPurviewGraphClient
    {
        public ConcurrentQueue<GraphCall> Calls { get; } = new();

        public Task<GraphResponse> PostJsonAsync(
            string operation,
            string path,
            JsonObject body,
            IReadOnlyDictionary<string, string>? extraHeaders = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Enqueue(new GraphCall(
                operation,
                path,
                body.DeepClone().AsObject(),
                extraHeaders is null
                    ? null
                    : new Dictionary<string, string>(extraHeaders)));
            return handler(operation, path, body, extraHeaders, cancellationToken);
        }
    }
}
