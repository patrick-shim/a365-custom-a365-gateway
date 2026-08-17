using System.Globalization;
using System.Text;

namespace ObsGateway;

public sealed record ServerConfig(
    string Host,
    int Port,
    string? ApiKey,
    long MaxRequestBytes);

public sealed record PurviewConfig(
    string ApplicationId,
    string AppName,
    string AppVersion,
    string GraphBaseUrl,
    TimeSpan RequestTimeout,
    TimeSpan ScopeCacheDuration,
    bool Enabled,
    bool FailClosed);

public sealed record AgentDetailsConfig(
    string AgentId,
    string AgentName,
    string AgentDescription,
    string AgentBlueprintId,
    string TenantId);

public sealed record ObservabilityConfig(
    bool Enabled,
    bool RemoteExportEnabled,
    bool ConsoleEnabled,
    bool UseS2SEndpoint,
    int ExporterTimeoutMilliseconds,
    string LogLevel,
    AgentDetailsConfig Agent);

public sealed record AppConfig(
    ServerConfig Server,
    PurviewConfig Purview,
    ObservabilityConfig Observability);

public static class GatewayConfigLoader
{
    public static AppConfig Load(IReadOnlyDictionary<string, string?>? values = null)
    {
        string? Read(string name) => values is null
            ? Environment.GetEnvironmentVariable(name)
            : values.TryGetValue(name, out var value) ? value : null;

        string? Optional(string name)
        {
            var value = Read(name)?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }

        string Required(string name) => Optional(name)
            ?? throw new Shared.ConfigurationException($"{name} is required");

        string Text(string name, string defaultValue) => Optional(name) ?? defaultValue;

        bool Boolean(string name, bool defaultValue)
        {
            var value = Optional(name);
            if (value is null)
            {
                return defaultValue;
            }

            return value.ToLowerInvariant() switch
            {
                "1" or "true" or "yes" or "on" => true,
                "0" or "false" or "no" or "off" => false,
                _ => throw new Shared.ConfigurationException($"{name} must be true or false"),
            };
        }

        double Number(string name, double defaultValue, double minimum)
        {
            var raw = Optional(name);
            var value = raw is null
                ? defaultValue
                : double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : double.NaN;
            if (!double.IsFinite(value) || value < minimum)
            {
                throw new Shared.ConfigurationException(
                    $"{name} must be a number >= {minimum.ToString("G", CultureInfo.InvariantCulture)}");
            }

            return value;
        }

        int Integer(string name, int defaultValue, int minimum, int maximum = int.MaxValue)
        {
            var raw = Optional(name);
            var valid = raw is null
                ? defaultValue
                : int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : int.MinValue;
            if (valid < minimum || valid > maximum)
            {
                throw new Shared.ConfigurationException(
                    $"{name} must be an integer between {minimum} and {maximum}");
            }

            return valid;
        }

        long LongInteger(
            string name,
            long defaultValue,
            long minimum,
            long maximum = long.MaxValue)
        {
            var raw = Optional(name);
            var valid = raw is null
                ? defaultValue
                : long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : long.MinValue;
            if (valid < minimum || valid > maximum)
            {
                throw new Shared.ConfigurationException(
                    $"{name} must be an integer between {minimum} and {maximum}");
            }

            return valid;
        }

        TimeSpan Seconds(string name, double defaultValue, double minimum)
        {
            var seconds = Number(name, defaultValue, minimum);
            try
            {
                return TimeSpan.FromSeconds(seconds);
            }
            catch (OverflowException error)
            {
                throw new Shared.ConfigurationException(
                    $"{name} is outside the supported duration range",
                    error);
            }
        }

        var observabilityEnabled = Boolean("ENABLE_A365_OBSERVABILITY", true);
        var graphBaseUrl = Text(
            "PURVIEW_GRAPH_BASE_URL",
            "https://graph.microsoft.com/v1.0").TrimEnd('/');

        return new AppConfig(
            new ServerConfig(
                Text("OBS_GATEWAY_HOST", "127.0.0.1"),
                Integer("OBS_GATEWAY_PORT", 4318, 1, 65_535),
                Optional("OBS_GATEWAY_API_KEY"),
                LongInteger(
                    "OBS_GATEWAY_MAX_REQUEST_BYTES",
                    1_048_576,
                    1,
                    int.MaxValue)),
            new PurviewConfig(
                Optional("PURVIEW_APPLICATION_ID") ?? Required("AGENT_ID"),
                Text("PURVIEW_APP_NAME", "Agent 365 Observability Gateway"),
                Text("PURVIEW_APP_VERSION", "1.0"),
                graphBaseUrl,
                Seconds("PURVIEW_TIMEOUT_SECONDS", 15, 0.001),
                Seconds("PURVIEW_SCOPE_CACHE_SECONDS", 3600, 0),
                Boolean("PURVIEW_DLP_ENABLED", true),
                Boolean("PURVIEW_DLP_FAIL_CLOSED", true)),
            new ObservabilityConfig(
                observabilityEnabled,
                observabilityEnabled && Boolean("ENABLE_A365_OBSERVABILITY_EXPORTER", true),
                Boolean("A365_OBSERVABILITY_CONSOLE", false),
                Boolean("A365_USE_S2S_ENDPOINT", true),
                Integer("A365_EXPORTER_TIMEOUT_MILLISECONDS", 30_000, 1),
                Text("A365_OBSERVABILITY_LOG_LEVEL", "Information"),
                new AgentDetailsConfig(
                    Required("AGENT365OBSERVABILITY__AGENTID"),
                    Required("AGENT365OBSERVABILITY__AGENTNAME"),
                    Required("AGENT365OBSERVABILITY__AGENTDESCRIPTION"),
                    Required("AGENT365OBSERVABILITY__AGENTBLUEPRINTID"),
                    Required("AGENT365OBSERVABILITY__TENANTID"))));
    }
}

public static class DotEnvFile
{
    public static string FindFromWorkingDirectory()
    {
        var explicitPath = Environment.GetEnvironmentVariable("OBS_GATEWAY_ENV_FILE")?.Trim();
        if (!string.IsNullOrEmpty(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        // Prefer the executable/project tree so `dotnet run --project ...`
        // cannot accidentally consume an unrelated .env from the caller's
        // working directory. Fall back to the working directory for published
        // layouts that keep their .env beside the launch directory.
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, ".env");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                if (File.Exists(Path.Combine(directory.FullName, "ObsGateway.slnx")))
                {
                    return candidate;
                }
            }
        }

        return Path.Combine(Directory.GetCurrentDirectory(), ".env");
    }

    public static void LoadIntoEnvironment(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        foreach (var pair in Parse(File.ReadAllLines(path)))
        {
            if (Environment.GetEnvironmentVariable(pair.Key) is null)
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }
    }

    public static IReadOnlyDictionary<string, string?> Parse(IEnumerable<string> lines)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var originalLine in lines)
        {
            var line = originalLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line[7..].TrimStart();
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            if (!IsEnvironmentName(key))
            {
                continue;
            }

            values[key] = ParseValue(line[(separator + 1)..].Trim());
        }

        return values;
    }

    private static bool IsEnvironmentName(string value)
    {
        if (value.Length == 0 || !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }

        return value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    private static string ParseValue(string value)
    {
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
        {
            return value[1..^1];
        }

        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            var result = new StringBuilder(value.Length - 2);
            for (var index = 1; index < value.Length - 1; index++)
            {
                if (value[index] != '\\' || index + 1 >= value.Length - 1)
                {
                    result.Append(value[index]);
                    continue;
                }

                result.Append(value[++index] switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '"' => '"',
                    '\\' => '\\',
                    var escaped => escaped,
                });
            }

            return result.ToString();
        }

        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '#' && (index == 0 || char.IsWhiteSpace(value[index - 1])))
            {
                return value[..index].TrimEnd();
            }
        }

        return value;
    }
}
