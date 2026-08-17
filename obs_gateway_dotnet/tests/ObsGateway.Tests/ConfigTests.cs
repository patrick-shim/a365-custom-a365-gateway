using System.Globalization;
using ObsGateway.Shared;

namespace ObsGateway.Tests;

public sealed class ConfigTests
{
    [Fact]
    public void Load_UsesGatewayParityDefaults()
    {
        var config = GatewayConfigLoader.Load(RequiredValues());

        Assert.Equal("127.0.0.1", config.Server.Host);
        Assert.Equal(4318, config.Server.Port);
        Assert.Null(config.Server.ApiKey);
        Assert.Equal(1_048_576L, config.Server.MaxRequestBytes);

        Assert.Equal("purview-app", config.Purview.ApplicationId);
        Assert.Equal("Agent 365 Observability Gateway", config.Purview.AppName);
        Assert.Equal("1.0", config.Purview.AppVersion);
        Assert.Equal("https://graph.microsoft.com/v1.0", config.Purview.GraphBaseUrl);
        Assert.Equal(TimeSpan.FromSeconds(15), config.Purview.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(3600), config.Purview.ScopeCacheDuration);
        Assert.True(config.Purview.Enabled);
        Assert.True(config.Purview.FailClosed);

        Assert.True(config.Observability.Enabled);
        Assert.True(config.Observability.RemoteExportEnabled);
        Assert.False(config.Observability.ConsoleEnabled);
        Assert.True(config.Observability.UseS2SEndpoint);
        Assert.Equal(30_000, config.Observability.ExporterTimeoutMilliseconds);
        Assert.Equal("Information", config.Observability.LogLevel);
    }

    [Theory]
    [InlineData("PURVIEW_DLP_ENABLED")]
    [InlineData("PURVIEW_DLP_FAIL_CLOSED")]
    [InlineData("ENABLE_A365_OBSERVABILITY")]
    [InlineData("ENABLE_A365_OBSERVABILITY_EXPORTER")]
    public void Load_RejectsInvalidBoolean(string setting)
    {
        var values = RequiredValues();
        values[setting] = "perhaps";

        var error = Assert.Throws<ConfigurationException>(
            () => GatewayConfigLoader.Load(values));

        Assert.Equal($"{setting} must be true or false", error.Message);
    }

    [Fact]
    public void Load_RejectsRequestLimitLargerThanTheInMemoryParserSupports()
    {
        var values = RequiredValues();
        values["OBS_GATEWAY_MAX_REQUEST_BYTES"] =
            ((long)int.MaxValue + 1).ToString(CultureInfo.InvariantCulture);

        var error = Assert.Throws<ConfigurationException>(
            () => GatewayConfigLoader.Load(values));

        Assert.Contains(
            "OBS_GATEWAY_MAX_REQUEST_BYTES must be an integer between",
            error.Message,
            StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> RequiredValues() => new()
    {
        ["AGENT_ID"] = "purview-app",
        ["AGENT365OBSERVABILITY__AGENTID"] = "agent-id",
        ["AGENT365OBSERVABILITY__AGENTNAME"] = "Test Agent",
        ["AGENT365OBSERVABILITY__AGENTDESCRIPTION"] = "Test description",
        ["AGENT365OBSERVABILITY__AGENTBLUEPRINTID"] = "blueprint-id",
        ["AGENT365OBSERVABILITY__TENANTID"] = "tenant-id",
    };
}
