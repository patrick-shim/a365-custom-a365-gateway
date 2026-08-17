using System.Collections.Concurrent;
using Microsoft.Agents.Authentication;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;

using M365AgenticTokenProvider = Microsoft.Agents.Authentication.IAgenticTokenProvider;

namespace ObsGateway.Auth;

/// <summary>
/// Supplies the scoped application tokens used by Microsoft Graph and the
/// Agent 365 observability exporter.
/// </summary>
public interface IAgentTokenProvider
{
    Task<string> GetGraphAccessTokenAsync(
        CancellationToken cancellationToken = default);

    Task RefreshObservabilityTokenAsync(
        CancellationToken cancellationToken = default);

    Task<string?> ResolveObservabilityTokenAsync(
        string agentId,
        string tenantId);
}

/// <summary>
/// Delegate for the first stage of the Agent 365 token exchange.
/// </summary>
public delegate Task<string> AgenticApplicationTokenAcquirer(
    string tenantId,
    string agentId,
    CancellationToken cancellationToken);

/// <summary>
/// Delegate for exchanging an Agent 365 assertion for a resource-specific
/// access token. Exposed so the exchange can be tested without Microsoft Entra.
/// </summary>
public delegate Task<string> ScopedAccessTokenAcquirer(
    string agentId,
    string tenantId,
    string clientAssertion,
    string scope,
    CancellationToken cancellationToken);

/// <summary>
/// Performs the two-stage Agent 365 assertion exchange and keeps the latest
/// observability token available to the exporter's token resolver.
/// </summary>
public sealed class AgentTokenProvider : IAgentTokenProvider, IDisposable
{
    public const string ServiceConnectionName = "SERVICE_CONNECTION";
    public const string ObservabilityScope =
        "api://9b975845-388f-4429-889e-eab1ef63949c/.default";
    public const string MicrosoftGraphScope =
        "https://graph.microsoft.com/.default";

    private readonly AgentDetailsConfig _agent;
    private readonly AgenticApplicationTokenAcquirer _acquireAgenticToken;
    private readonly ScopedAccessTokenAcquirer _acquireScopedToken;
    private readonly ConcurrentDictionary<string, string> _tokenCache = new();
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private bool _disposed;

    /// <summary>
    /// Creates a provider backed by the named Microsoft Agents SDK connection.
    /// </summary>
    public AgentTokenProvider(
        IConnections connections,
        AgentDetailsConfig agent,
        string connectionName = ServiceConnectionName)
        : this(
            agent,
            CreateAgenticTokenAcquirer(connections, connectionName),
            AcquireScopedTokenWithMsalAsync)
    {
    }

    /// <summary>
    /// Creates a provider from replaceable acquisition delegates. This overload
    /// is useful for deterministic tests and non-default hosting environments.
    /// </summary>
    public AgentTokenProvider(
        AgentDetailsConfig agent,
        AgenticApplicationTokenAcquirer acquireAgenticToken,
        ScopedAccessTokenAcquirer acquireScopedToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(acquireAgenticToken);
        ArgumentNullException.ThrowIfNull(acquireScopedToken);

        _agent = agent;
        _acquireAgenticToken = acquireAgenticToken;
        _acquireScopedToken = acquireScopedToken;
    }

    public Task<string> GetGraphAccessTokenAsync(
        CancellationToken cancellationToken = default) =>
        AcquireAccessTokenAsync(MicrosoftGraphScope, cancellationToken);

    public async Task RefreshObservabilityTokenAsync(
        CancellationToken cancellationToken = default)
    {
        _ = await AcquireAccessTokenAsync(
            ObservabilityScope,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<string?> ResolveObservabilityTokenAsync(
        string agentId,
        string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ThrowIfDisposed();

        var token = _tokenCache.TryGetValue(
            TokenKey(agentId, tenantId, ObservabilityScope),
            out var cachedToken)
            ? cachedToken
            : null;
        return Task.FromResult<string?>(token);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tokenCache.Clear();
        _tokenGate.Dispose();
    }

    private async Task<string> AcquireAccessTokenAsync(
        string scope,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var agenticToken = await _acquireAgenticToken(
                _agent.TenantId,
                _agent.AgentId,
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(agenticToken))
            {
                throw new InvalidOperationException(
                    "Unable to acquire the Agent 365 application token");
            }

            var accessToken = await _acquireScopedToken(
                _agent.AgentId,
                _agent.TenantId,
                agenticToken,
                scope,
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new InvalidOperationException(
                    "Unable to acquire the Agent 365 scoped access token");
            }

            _tokenCache[TokenKey(_agent.AgentId, _agent.TenantId, scope)] =
                accessToken;
            return accessToken;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private static AgenticApplicationTokenAcquirer CreateAgenticTokenAcquirer(
        IConnections connections,
        string connectionName)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionName);

        var connection = connections.GetConnection(connectionName);
        if (connection is not M365AgenticTokenProvider agenticTokens)
        {
            throw new InvalidOperationException(
                $"Connection '{connectionName}' does not support Agent 365 " +
                "application-token acquisition");
        }

        return agenticTokens.GetAgenticApplicationTokenAsync;
    }

    private static async Task<string> AcquireScopedTokenWithMsalAsync(
        string agentId,
        string tenantId,
        string clientAssertion,
        string scope,
        CancellationToken cancellationToken)
    {
        var application = ConfidentialClientApplicationBuilder
            .Create(agentId)
            .WithAuthority($"https://login.microsoftonline.com/{tenantId}")
            .WithClientAssertion(
                (AssertionRequestOptions _) =>
                    Task.FromResult(clientAssertion))
            .WithLegacyCacheCompatibility(false)
            .Build();

        var result = await application
            .AcquireTokenForClient([scope])
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);

        return result.AccessToken;
    }

    private static string TokenKey(
        string agentId,
        string tenantId,
        string scope) => $"{agentId}:{tenantId}:{scope}";

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
