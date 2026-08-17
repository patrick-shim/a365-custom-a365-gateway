using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ObsGateway.Purview;
using ObsGateway.Shared;

namespace ObsGateway.Tests;

public sealed class PurviewGraphClientTests
{
    [Fact]
    public async Task PostJsonAsync_ClassifiesRequestTimeout()
    {
        var handler = new DelegateHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        });
        using var httpClient = new HttpClient(handler);
        var client = CreateClient(
            httpClient,
            timeout: TimeSpan.FromMilliseconds(25));

        var error = await Assert.ThrowsAsync<GraphTimeoutException>(
            () => client.PostJsonAsync(
                "processContent",
                "/test",
                new JsonObject()));

        Assert.Contains(
            "processContent timed out after 25 ms",
            error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostJsonAsync_RejectsNonObjectJson()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(
            Response(HttpStatusCode.OK, "[]")));
        using var httpClient = new HttpClient(handler);
        var client = CreateClient(httpClient);

        await Assert.ThrowsAsync<GraphResponseException>(
            () => client.PostJsonAsync(
                "processContent",
                "/test",
                new JsonObject()));
    }

    [Fact]
    public async Task PostJsonAsync_ClassifiesNonSuccessResponse()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(
            Response(HttpStatusCode.BadRequest, "{\"error\":\"bad request\"}")));
        using var httpClient = new HttpClient(handler);
        var client = CreateClient(httpClient);

        var error = await Assert.ThrowsAsync<GraphHttpException>(
            () => client.PostJsonAsync(
                "computeProtectionScopes",
                "/test",
                new JsonObject()));

        Assert.Equal("computeProtectionScopes", error.Operation);
        Assert.Equal(400, error.StatusCode);
        Assert.Equal("{\"error\":\"bad request\"}", error.ResponseBody);
    }

    [Fact]
    public async Task PostJsonAsync_UsesTokenAndRequiredHeaders()
    {
        HttpMethod? method = null;
        Uri? requestUri = null;
        string? authorizationScheme = null;
        string? authorizationParameter = null;
        string? requestId = null;
        string? contentType = null;
        string? ifNoneMatch = null;
        string? requestBody = null;
        var tokenCalls = 0;
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            method = request.Method;
            requestUri = request.RequestUri;
            authorizationScheme = request.Headers.Authorization?.Scheme;
            authorizationParameter = request.Headers.Authorization?.Parameter;
            requestId = request.Headers.TryGetValues("Client-Request-Id", out var requestIds)
                ? requestIds.Single()
                : null;
            contentType = request.Content?.Headers.ContentType?.MediaType;
            ifNoneMatch = request.Headers.TryGetValues("If-None-Match", out var etags)
                ? etags.Single()
                : null;
            requestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            var response = Response(HttpStatusCode.OK, "{\"policyActions\":[]}");
            response.Headers.TryAddWithoutValidation("ETag", "\"policy-v1\"");
            return response;
        });
        using var httpClient = new HttpClient(handler);
        var client = CreateClient(
            httpClient,
            tokenProvider: _ =>
            {
                Interlocked.Increment(ref tokenCalls);
                return Task.FromResult("graph-token");
            });

        var response = await client.PostJsonAsync(
            "processContent",
            "/users/user%40example.com/dataSecurityAndGovernance/processContent",
            new JsonObject { ["sample"] = "value" },
            new Dictionary<string, string>
            {
                ["If-None-Match"] = "\"policy-v1\"",
            });

        Assert.Equal(1, tokenCalls);
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal(
            "https://graph.microsoft.com/v1.0/users/user%40example.com/dataSecurityAndGovernance/processContent",
            requestUri?.AbsoluteUri);
        Assert.Equal("Bearer", authorizationScheme);
        Assert.Equal("graph-token", authorizationParameter);
        Assert.True(Guid.TryParse(requestId, out _));
        Assert.Equal("application/json", contentType);
        Assert.Equal("\"policy-v1\"", ifNoneMatch);
        Assert.Equal("{\"sample\":\"value\"}", requestBody);
        Assert.Equal("\"policy-v1\"", response.ETag);
        Assert.Equal(200, response.StatusCode);
        Assert.Empty(response.Body["policyActions"]!.AsArray());
    }

    private static PurviewGraphClient CreateClient(
        HttpClient httpClient,
        TimeSpan? timeout = null,
        Func<CancellationToken, Task<string>>? tokenProvider = null) =>
        new(
            new PurviewConfig(
                "app-id",
                "Test Gateway",
                "1.0",
                "https://graph.microsoft.com/v1.0",
                timeout ?? TimeSpan.FromSeconds(1),
                TimeSpan.FromHours(1),
                Enabled: true,
                FailClosed: true),
            httpClient,
            tokenProvider ?? (_ => Task.FromResult("test-token")));

    private static HttpResponseMessage Response(
        HttpStatusCode statusCode,
        string body) =>
        new(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
