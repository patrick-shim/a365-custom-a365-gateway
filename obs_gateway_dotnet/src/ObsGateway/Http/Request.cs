using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ObsGateway.Shared;

namespace ObsGateway.Http;

public static class GatewayRequest
{
    public static async Task<JsonDocument> ReadJsonBodyAsync(
        HttpRequest request,
        long maxRequestBytes,
        CancellationToken cancellationToken = default)
    {
        var mediaType = request.ContentType?.Split(';', 2)[0].Trim();
        if (!string.Equals(mediaType, "application/json", StringComparison.Ordinal))
        {
            throw new ValidationException("Content-Type must be application/json");
        }

        var contentLength = request.ContentLength ?? 0;
        if (contentLength <= 0 || contentLength > maxRequestBytes)
        {
            throw new ValidationException(
                $"request body must be between 1 and {maxRequestBytes} bytes");
        }

        using var content = new MemoryStream(
            contentLength <= int.MaxValue ? (int)contentLength : 0);
        var buffer = new byte[81_920];
        long received = 0;
        while (true)
        {
            var read = await request.Body.ReadAsync(
                buffer,
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            received += read;
            if (received > maxRequestBytes)
            {
                throw new ValidationException(
                    $"request body must be between 1 and {maxRequestBytes} bytes");
            }

            await content.WriteAsync(
                buffer.AsMemory(0, read),
                cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return JsonDocument.Parse(content.GetBuffer().AsMemory(0, (int)content.Length));
        }
        catch (JsonException error)
        {
            throw new ValidationException(
                "request body must contain valid JSON",
                error);
        }
    }

    public static bool IsAuthorized(HttpRequest request, string? expectedApiKey)
    {
        if (string.IsNullOrEmpty(expectedApiKey))
        {
            return true;
        }

        var expected = Encoding.UTF8.GetBytes($"Bearer {expectedApiKey}");
        var supplied = Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString());
        return supplied.Length == expected.Length
            && CryptographicOperations.FixedTimeEquals(supplied, expected);
    }
}
