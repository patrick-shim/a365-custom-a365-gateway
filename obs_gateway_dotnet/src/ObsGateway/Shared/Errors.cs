namespace ObsGateway.Shared;

public class ConfigurationException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public class ValidationException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public class PurviewDlpException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public sealed class GraphTimeoutException(
    string operation,
    TimeSpan timeout,
    Exception? innerException = null)
    : PurviewDlpException(
        $"Microsoft Graph {operation} timed out after {FormatMilliseconds(timeout)} ms",
        innerException)
{
    private static string FormatMilliseconds(TimeSpan timeout) =>
        timeout.TotalMilliseconds.ToString("G", System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class GraphHttpException(
    string operation,
    int statusCode,
    string responseBody)
    : PurviewDlpException(
        $"Microsoft Graph {operation} returned HTTP {statusCode}: {responseBody}")
{
    public string Operation { get; } = operation;
    public int StatusCode { get; } = statusCode;
    public string ResponseBody { get; } = responseBody;
}

public sealed class GraphResponseException(
    string operation,
    Exception? innerException = null)
    : PurviewDlpException(
        $"Microsoft Graph {operation} returned an unexpected response",
        innerException);
