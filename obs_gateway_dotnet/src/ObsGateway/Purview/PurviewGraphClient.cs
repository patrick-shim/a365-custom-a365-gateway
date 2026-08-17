using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ObsGateway.Shared;

namespace ObsGateway.Purview;

public sealed record GraphResponse(JsonObject Body, string? ETag, int StatusCode);

public interface IPurviewGraphClient
{
    Task<GraphResponse> PostJsonAsync(
        string operation,
        string path,
        JsonObject body,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        CancellationToken cancellationToken = default);
}

public sealed class PurviewGraphClient(
    PurviewConfig config,
    HttpClient httpClient,
    Func<CancellationToken, Task<string>> accessTokenProvider)
    : IPurviewGraphClient
{
    public async Task<GraphResponse> PostJsonAsync(
        string operation,
        string path,
        JsonObject body,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        CancellationToken cancellationToken = default)
    {
        string accessToken;
        try
        {
            accessToken = await accessTokenProvider(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (PurviewDlpException)
        {
            throw;
        }
        catch (Exception error)
        {
            throw new PurviewDlpException(
                $"Cannot reach Microsoft Graph during {operation}: {error.Message}",
                error);
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{config.GraphBaseUrl}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("Client-Request-Id", Guid.NewGuid().ToString());
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        if (extraHeaders is not null)
        {
            foreach (var header in extraHeaders)
            {
                request.Headers.Remove(header.Key);
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        using var timeout = new CancellationTokenSource(config.RequestTimeout);
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);

        HttpResponseMessage? response = null;
        string responseText;
        try
        {
            response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                linkedCancellation.Token).ConfigureAwait(false);
            responseText = await response.Content.ReadAsStringAsync(
                linkedCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
            when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            response?.Dispose();
            throw new GraphTimeoutException(operation, config.RequestTimeout, error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            response?.Dispose();
            throw;
        }
        catch (PurviewDlpException)
        {
            response?.Dispose();
            throw;
        }
        catch (Exception error)
        {
            response?.Dispose();
            throw new PurviewDlpException(
                $"Cannot reach Microsoft Graph during {operation}: {error.Message}",
                error);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new GraphHttpException(
                    operation,
                    (int)response.StatusCode,
                    responseText);
            }

            JsonObject responseBody;
            if (string.IsNullOrEmpty(responseText))
            {
                responseBody = new JsonObject();
            }
            else
            {
                try
                {
                    responseBody = JsonNode.Parse(responseText) as JsonObject
                        ?? throw new GraphResponseException(operation);
                }
                catch (GraphResponseException)
                {
                    throw;
                }
                catch (JsonException error)
                {
                    throw new GraphResponseException(operation, error);
                }
            }

            return new GraphResponse(
                responseBody,
                response.Headers.ETag?.ToString(),
                (int)response.StatusCode);
        }
    }
}
