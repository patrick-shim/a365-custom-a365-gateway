using System.Collections.Concurrent;
using ObsGateway.Auth;

namespace ObsGateway.Tests;

public sealed class AgentTokenProviderTests
{
    [Fact]
    public async Task ConcurrentRequests_SerializeTheCompleteTwoStageExchange()
    {
        var calls = new ConcurrentQueue<string>();
        var firstExchangeEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondExchangeEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstExchange = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var exchangeNumber = 0;
        var activeExchanges = 0;
        var maximumActiveExchanges = 0;

        using var provider = new AgentTokenProvider(
            Agent(),
            async (tenantId, agentId, cancellationToken) =>
            {
                Assert.Equal("tenant-id", tenantId);
                Assert.Equal("agent-id", agentId);

                var current = Interlocked.Increment(ref activeExchanges);
                UpdateMaximum(ref maximumActiveExchanges, current);
                var number = Interlocked.Increment(ref exchangeNumber);
                calls.Enqueue($"assertion:{number}");

                if (number == 1)
                {
                    firstExchangeEntered.SetResult(true);
                    await releaseFirstExchange.Task.WaitAsync(cancellationToken);
                }
                else
                {
                    secondExchangeEntered.SetResult(true);
                }

                return $"assertion-{number}";
            },
            (agentId, tenantId, assertion, scope, _) =>
            {
                calls.Enqueue($"scoped:{assertion}:{scope}");
                Interlocked.Decrement(ref activeExchanges);
                return Task.FromResult($"token-for-{scope}");
            });

        var graphToken = provider.GetGraphAccessTokenAsync();
        await firstExchangeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var observabilityRefresh = provider.RefreshObservabilityTokenAsync();
        var prematureSecondStage = await Task.WhenAny(
            secondExchangeEntered.Task,
            Task.Delay(TimeSpan.FromMilliseconds(50)));
        Assert.NotSame(secondExchangeEntered.Task, prematureSecondStage);

        releaseFirstExchange.SetResult(true);
        await Task.WhenAll(graphToken, observabilityRefresh)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, maximumActiveExchanges);
        Assert.Equal(
            [
                "assertion:1",
                $"scoped:assertion-1:{AgentTokenProvider.MicrosoftGraphScope}",
                "assertion:2",
                $"scoped:assertion-2:{AgentTokenProvider.ObservabilityScope}",
            ],
            calls);
    }

    [Fact]
    public async Task AcquiresCorrectScopes_AndOnlyResolvesCachedObservabilityToken()
    {
        var assertions = 0;
        var requests = new ConcurrentQueue<ScopedRequest>();
        using var provider = new AgentTokenProvider(
            Agent(),
            (_, _, _) => Task.FromResult(
                $"assertion-{Interlocked.Increment(ref assertions)}"),
            (agentId, tenantId, assertion, scope, _) =>
            {
                requests.Enqueue(new ScopedRequest(
                    agentId,
                    tenantId,
                    assertion,
                    scope));
                return Task.FromResult($"access:{assertion}:{scope}");
            });

        var graphToken = await provider.GetGraphAccessTokenAsync();

        Assert.Equal(
            $"access:assertion-1:{AgentTokenProvider.MicrosoftGraphScope}",
            graphToken);
        Assert.Null(await provider.ResolveObservabilityTokenAsync(
            "agent-id",
            "tenant-id"));

        await provider.RefreshObservabilityTokenAsync();

        Assert.Equal(
            $"access:assertion-2:{AgentTokenProvider.ObservabilityScope}",
            await provider.ResolveObservabilityTokenAsync(
                "agent-id",
                "tenant-id"));
        Assert.Null(await provider.ResolveObservabilityTokenAsync(
            "different-agent",
            "tenant-id"));
        Assert.Null(await provider.ResolveObservabilityTokenAsync(
            "agent-id",
            "different-tenant"));

        Assert.Equal(
            [
                new ScopedRequest(
                    "agent-id",
                    "tenant-id",
                    "assertion-1",
                    AgentTokenProvider.MicrosoftGraphScope),
                new ScopedRequest(
                    "agent-id",
                    "tenant-id",
                    "assertion-2",
                    AgentTokenProvider.ObservabilityScope),
            ],
            requests);
    }

    [Fact]
    public async Task FailedExchange_ReleasesTheSerializationGateForNextRequest()
    {
        var attempts = 0;
        using var provider = new AgentTokenProvider(
            Agent(),
            (_, _, _) => Task.FromResult("assertion"),
            (_, _, _, scope, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new InvalidOperationException("synthetic failure");
                }

                return Task.FromResult($"recovered:{scope}");
            });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.GetGraphAccessTokenAsync());
        Assert.Equal("synthetic failure", failure.Message);

        var recovered = await provider.GetGraphAccessTokenAsync()
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(
            $"recovered:{AgentTokenProvider.MicrosoftGraphScope}",
            recovered);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task EmptyTokens_AreRejectedAndNeverCached()
    {
        using var emptyAssertionProvider = new AgentTokenProvider(
            Agent(),
            (_, _, _) => Task.FromResult(" "),
            (_, _, _, _, _) => Task.FromResult("unreachable"));

        var assertionError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => emptyAssertionProvider.RefreshObservabilityTokenAsync());
        Assert.Equal(
            "Unable to acquire the Agent 365 application token",
            assertionError.Message);
        Assert.Null(await emptyAssertionProvider.ResolveObservabilityTokenAsync(
            "agent-id",
            "tenant-id"));

        using var emptyAccessTokenProvider = new AgentTokenProvider(
            Agent(),
            (_, _, _) => Task.FromResult("assertion"),
            (_, _, _, _, _) => Task.FromResult(string.Empty));

        var accessTokenError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => emptyAccessTokenProvider.RefreshObservabilityTokenAsync());
        Assert.Equal(
            "Unable to acquire the Agent 365 scoped access token",
            accessTokenError.Message);
        Assert.Null(await emptyAccessTokenProvider.ResolveObservabilityTokenAsync(
            "agent-id",
            "tenant-id"));
    }

    private static AgentDetailsConfig Agent() => new(
        "agent-id",
        "Test Agent",
        "Test description",
        "blueprint-id",
        "tenant-id");

    private static void UpdateMaximum(ref int target, int candidate)
    {
        var observed = Volatile.Read(ref target);
        while (candidate > observed)
        {
            var original = Interlocked.CompareExchange(
                ref target,
                candidate,
                observed);
            if (original == observed)
            {
                return;
            }

            observed = original;
        }
    }

    private sealed record ScopedRequest(
        string AgentId,
        string TenantId,
        string Assertion,
        string Scope);
}
