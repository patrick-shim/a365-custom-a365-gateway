using System.Diagnostics;
using ObsGateway.Purview;
using ObsGateway.Shared;
using ObsGateway.Telemetry;

namespace ObsGateway.Http;

public sealed class GatewayServer(
    AppConfig config,
    IDlpEvaluator dlp,
    ITelemetryExporter exporter,
    ILogger<GatewayServer> logger)
{
    public async Task HandleAsync(HttpContext context)
    {
        var requestId = context.Request.Headers["Client-Request-Id"].ToString();
        if (string.IsNullOrEmpty(requestId))
        {
            requestId = Guid.NewGuid().ToString();
        }

        context.Response.Headers.Server = "A365ObservabilityGateway/1.0";
        context.Response.Headers["Client-Request-Id"] = requestId;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await RouteAsync(context, requestId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            logger.LogInformation(
                "Gateway request was cancelled request_id={RequestId} method={Method} path={Path}",
                requestId,
                context.Request.Method,
                context.Request.Path);
        }
        catch (Exception error)
        {
            logger.LogError(
                error,
                "Unexpected gateway request failure request_id={RequestId} method={Method} path={Path}",
                requestId,
                context.Request.Method,
                context.Request.Path);
            if (!context.Response.HasStarted)
            {
                await GatewayResponse.WriteJsonAsync(
                    context.Response,
                    StatusCodes.Status500InternalServerError,
                    new { error = error.Message },
                    context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                context.Abort();
            }
        }
        finally
        {
            logger.LogInformation(
                "request_id={RequestId} method={Method} path={Path} status={Status} duration_ms={Duration}",
                requestId,
                context.Request.Method,
                context.Request.Path,
                context.Response.StatusCode,
                stopwatch.ElapsedMilliseconds);
        }
    }

    private async Task RouteAsync(HttpContext context, string requestId)
    {
        var request = context.Request;
        var path = request.Path.Value ?? "/";
        if (HttpMethods.IsGet(request.Method) && path == "/health")
        {
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status200OK,
                new { status = "ok", purview_dlp_enabled = dlp.Enabled },
                context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (!HttpMethods.IsPost(request.Method)
            || path is not ("/v1/telemetry" or "/v1/dlp/evaluate"))
        {
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status404NotFound,
                new { error = "not found" },
                context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (!GatewayRequest.IsAuthorized(request, config.Server.ApiKey))
        {
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status401Unauthorized,
                new { error = "unauthorized" },
                context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (path == "/v1/dlp/evaluate")
        {
            await HandleDlpAsync(context, requestId).ConfigureAwait(false);
        }
        else
        {
            await HandleTelemetryAsync(context).ConfigureAwait(false);
        }
    }

    private async Task HandleTelemetryAsync(HttpContext context)
    {
        try
        {
            using var body = await GatewayRequest.ReadJsonBodyAsync(
                context.Request,
                config.Server.MaxRequestBytes,
                context.RequestAborted).ConfigureAwait(false);
            var telemetryEvent = TelemetryEvent.Parse(body.RootElement);
            var eventId = await exporter.ExportAsync(
                telemetryEvent,
                context.RequestAborted).ConfigureAwait(false);
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status202Accepted,
                new { status = "exported", event_id = eventId },
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (ValidationException error)
        {
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status400BadRequest,
                new { error = error.Message },
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            logger.LogError(error, "Failed to export Agent 365 telemetry");
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status500InternalServerError,
                new { error = error.Message },
                context.RequestAborted).ConfigureAwait(false);
        }
    }

    private async Task HandleDlpAsync(HttpContext context, string requestId)
    {
        try
        {
            using var body = await GatewayRequest.ReadJsonBodyAsync(
                context.Request,
                config.Server.MaxRequestBytes,
                context.RequestAborted).ConfigureAwait(false);
            var input = DlpEvaluation.Parse(body.RootElement);
            var decision = await dlp.EvaluateAsync(
                input,
                context.RequestAborted).ConfigureAwait(false);
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status200OK,
                decision.ToResponse(),
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception error) when (error is ValidationException or ArgumentException)
        {
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status400BadRequest,
                new { error = error.Message },
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (PurviewDlpException error)
        {
            logger.LogError(
                error,
                "Purview DLP evaluation failed request_id={RequestId}",
                requestId);
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status502BadGateway,
                new
                {
                    error = "Purview DLP evaluation failed; activity blocked",
                    blocked = true,
                },
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            logger.LogError(
                error,
                "Unexpected Purview DLP failure request_id={RequestId}",
                requestId);
            await GatewayResponse.WriteJsonAsync(
                context.Response,
                StatusCodes.Status500InternalServerError,
                new { error = error.Message, blocked = true },
                context.RequestAborted).ConfigureAwait(false);
        }
    }
}
