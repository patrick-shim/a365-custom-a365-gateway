using Microsoft.Agents.Authentication;
using Microsoft.Agents.Authentication.Msal;
using ObsGateway.Auth;
using ObsGateway.Http;
using ObsGateway.Purview;
using ObsGateway.Telemetry;

namespace ObsGateway;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            DotEnvFile.LoadIntoEnvironment(DotEnvFile.FindFromWorkingDirectory());
            var config = GatewayConfigLoader.Load();

            var builder = WebApplication.CreateBuilder(args);
            builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
            builder.WebHost.UseUrls($"http://{config.Server.Host}:{config.Server.Port}");

            if (!Enum.TryParse<LogLevel>(
                    config.Observability.LogLevel,
                    ignoreCase: true,
                    out var observabilityLogLevel))
            {
                observabilityLogLevel = LogLevel.Information;
            }

            builder.Logging.AddFilter(
                "Microsoft.Agents.A365.Observability",
                observabilityLogLevel);
            builder.Logging.AddFilter("Microsoft.OpenTelemetry", observabilityLogLevel);

            builder.Services.AddSingleton(config);
            builder.Services.AddSingleton(config.Server);
            builder.Services.AddSingleton(config.Purview);
            builder.Services.AddSingleton(config.Observability);
            builder.Services.AddSingleton(config.Observability.Agent);

            builder.Services.AddDefaultMsalAuth(builder.Configuration);
            builder.Services.AddSingleton<IConnections>(services =>
                new ConfigurationConnections(services, builder.Configuration));
            builder.Services.AddSingleton<AgentTokenProvider>();
            builder.Services.AddSingleton<IAgentTokenProvider>(services =>
                services.GetRequiredService<AgentTokenProvider>());

            builder.Services.AddHttpClient(
                "PurviewGraph",
                client => client.Timeout = Timeout.InfiniteTimeSpan);
            builder.Services.AddSingleton<IPurviewGraphClient>(services =>
                new PurviewGraphClient(
                    config.Purview,
                    services.GetRequiredService<IHttpClientFactory>()
                        .CreateClient("PurviewGraph"),
                    services.GetRequiredService<IAgentTokenProvider>()
                        .GetGraphAccessTokenAsync));
            builder.Services.AddSingleton<IDlpEvaluator, DlpService>();

            builder.Services.AddSingleton<Agent365TelemetryExporter>();
            builder.Services.AddSingleton<ITelemetryExporter>(services =>
                services.GetRequiredService<Agent365TelemetryExporter>());
            builder.Services.AddSingleton<GatewayServer>();

            await using var app = builder.Build();
            var tokens = app.Services.GetRequiredService<IAgentTokenProvider>();
            _ = app.Services.GetRequiredService<ITelemetryExporter>();
            _ = app.Services.GetRequiredService<IDlpEvaluator>();

            // Keep startup behavior aligned with the Python and Node gateways:
            // remote-export authentication must succeed before the port opens.
            if (config.Observability.RemoteExportEnabled)
            {
                await tokens.RefreshObservabilityTokenAsync().ConfigureAwait(false);
            }

            var gateway = app.Services.GetRequiredService<GatewayServer>();
            app.Run(gateway.HandleAsync);
            app.Lifetime.ApplicationStopping.Register(
                () => Console.WriteLine("\nStopping observability gateway."));

            await app.StartAsync().ConfigureAwait(false);
            Console.WriteLine(
                "Agent 365 observability gateway listening on " +
                $"http://{config.Server.Host}:{config.Server.Port}");
            Console.WriteLine($"Purview DLP enabled: {config.Purview.Enabled}");
            Console.WriteLine("DLP endpoint: POST /v1/dlp/evaluate");
            Console.WriteLine("Telemetry endpoint: POST /v1/telemetry");
            await app.WaitForShutdownAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Gateway failed: {error.Message}");
            return 1;
        }
    }
}
