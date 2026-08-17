/** HTTP routing only; feature modules own validation and business behavior. */

import { randomUUID } from "node:crypto";
import {
  createServer,
  type IncomingMessage,
  type Server,
  type ServerResponse,
} from "node:http";

import type { DlpEvaluator } from "../purview/dlp-service.js";
import {
  parseDlpEvaluation,
  serializeDlpDecision,
} from "../purview/dlp-types.js";
import {
  PurviewDlpError,
  ValidationError,
  errorMessage,
} from "../shared/errors.js";
import type { TelemetryExporter } from "../telemetry/telemetry-exporter.js";
import { parseTelemetryEvent } from "../telemetry/telemetry-event.js";
import { isAuthorized, readJsonBody } from "./request.js";
import { sendJson } from "./response.js";

export interface GatewayDependencies {
  exporter: TelemetryExporter;
  dlp: DlpEvaluator;
  apiKey?: string;
  maxRequestBytes?: number;
}

export function createGatewayServer(dependencies: GatewayDependencies): Server {
  return createServer(async (request, response) => {
    const requestId = request.headers["client-request-id"] ?? randomUUID();
    response.setHeader("Server", "A365ObservabilityGateway/1.0");
    response.setHeader("Client-Request-Id", requestId);
    const startedAt = Date.now();
    response.once("finish", () => {
      console.info(
        `request_id=${String(requestId)} method=${request.method ?? "UNKNOWN"} ` +
          `path=${request.url ?? "/"} status=${response.statusCode} ` +
          `duration_ms=${Date.now() - startedAt}`,
      );
    });
    try {
      await routeRequest(request, response, dependencies, String(requestId));
    } catch (error) {
      logFailure("Unexpected gateway request failure", error, request, requestId, startedAt);
      if (!response.headersSent) {
        sendJson(response, 500, { error: errorMessage(error) });
      } else {
        response.destroy(error instanceof Error ? error : undefined);
      }
    }
  });
}

async function routeRequest(
  request: IncomingMessage,
  response: ServerResponse,
  dependencies: GatewayDependencies,
  requestId: string,
): Promise<void> {
  const path = new URL(request.url ?? "/", "http://gateway.local").pathname;
  if (request.method === "GET" && path === "/health") {
    sendJson(response, 200, {
      status: "ok",
      purview_dlp_enabled: dependencies.dlp.enabled,
    });
    return;
  }

  if (
    request.method !== "POST" ||
    !["/v1/telemetry", "/v1/dlp/evaluate"].includes(path)
  ) {
    sendJson(response, 404, { error: "not found" });
    return;
  }
  if (!isAuthorized(request, dependencies.apiKey)) {
    sendJson(response, 401, { error: "unauthorized" });
    return;
  }

  const maxBytes = dependencies.maxRequestBytes ?? 1_048_576;
  if (path === "/v1/dlp/evaluate") {
    await handleDlp(request, response, dependencies.dlp, maxBytes, requestId);
  } else {
    await handleTelemetry(request, response, dependencies.exporter, maxBytes);
  }
}

async function handleTelemetry(
  request: IncomingMessage,
  response: ServerResponse,
  exporter: TelemetryExporter,
  maxRequestBytes: number,
): Promise<void> {
  try {
    const event = parseTelemetryEvent(await readJsonBody(request, maxRequestBytes));
    const eventId = await exporter.export(event);
    sendJson(response, 202, { status: "exported", event_id: eventId });
  } catch (error) {
    if (error instanceof ValidationError) {
      sendJson(response, 400, { error: error.message });
      return;
    }
    console.error("Failed to export Agent 365 telemetry", error);
    sendJson(response, 500, { error: errorMessage(error) });
  }
}

async function handleDlp(
  request: IncomingMessage,
  response: ServerResponse,
  dlp: DlpEvaluator,
  maxRequestBytes: number,
  requestId: string,
): Promise<void> {
  try {
    const input = parseDlpEvaluation(await readJsonBody(request, maxRequestBytes));
    const decision = await dlp.evaluate(input);
    sendJson(response, 200, serializeDlpDecision(decision));
  } catch (error) {
    if (error instanceof ValidationError || error instanceof TypeError) {
      sendJson(response, 400, { error: error.message });
      return;
    }
    if (error instanceof PurviewDlpError) {
      console.error(`Purview DLP evaluation failed request_id=${requestId}: ${error.message}`);
      sendJson(response, 502, {
        error: "Purview DLP evaluation failed; activity blocked",
        blocked: true,
      });
      return;
    }
    console.error(`Unexpected Purview DLP failure request_id=${requestId}`, error);
    sendJson(response, 500, { error: errorMessage(error), blocked: true });
  }
}

function logFailure(
  message: string,
  error: unknown,
  request: IncomingMessage,
  requestId: string | string[],
  startedAt: number,
): void {
  console.error(
    `${message} request_id=${requestId} method=${request.method} ` +
      `path=${request.url} duration_ms=${Date.now() - startedAt}`,
    error,
  );
}
