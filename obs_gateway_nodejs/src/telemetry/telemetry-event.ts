/** Validated representation of the agent-to-gateway telemetry contract. */

import { ValidationError } from "../shared/errors.js";

export { ValidationError } from "../shared/errors.js";

export const SCHEMA_VERSION = "1.0";

export interface Caller {
  userId: string;
  email: string | null;
  name: string | null;
  clientIp: string;
}

export interface InferenceEndpoint {
  hostname: string;
  port: number;
}

export interface TokenUsage {
  inputTokens: number | null;
  outputTokens: number | null;
}

export interface ErrorDetails {
  errorType: string;
  message: string;
}

export interface TelemetryEvent {
  eventId: string;
  sessionId: string;
  conversationId: string;
  channel: string;
  userInput: string;
  output: string;
  model: string;
  providerName: string;
  endpoint: InferenceEndpoint;
  caller: Caller;
  usage: TokenUsage;
  finishReason: string | null;
  error: ErrorDetails | null;
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function requiredString(data: Record<string, unknown>, name: string): string {
  const value = data[name];
  if (typeof value !== "string" || !value.trim()) {
    throw new ValidationError(`${name} must be a non-empty string`);
  }
  return value;
}

function optionalString(value: unknown, name: string): string | null {
  if (value === undefined || value === null) {
    return null;
  }
  if (typeof value !== "string") {
    throw new ValidationError(`${name} must be a string or null`);
  }
  return value;
}

function optionalTokenCount(value: unknown, name: string): number | null {
  if (value === undefined || value === null) {
    return null;
  }
  if (!Number.isInteger(value) || (value as number) < 0) {
    throw new ValidationError(`${name} must be a non-negative integer or null`);
  }
  return value as number;
}

function parseCaller(value: unknown): Caller {
  if (!isObject(value)) {
    throw new ValidationError("caller must be an object");
  }
  return {
    userId: requiredString(value, "id"),
    email: optionalString(value.email, "caller.email"),
    name: optionalString(value.name, "caller.name"),
    clientIp: String(value.client_ip || "127.0.0.1"),
  };
}

function parseEndpoint(value: unknown): InferenceEndpoint {
  if (!isObject(value)) {
    throw new ValidationError("inference_endpoint must be an object");
  }
  const port = value.port;
  if (!Number.isInteger(port)) {
    throw new ValidationError("inference_endpoint.port must be an integer");
  }
  if ((port as number) < 1 || (port as number) > 65_535) {
    throw new ValidationError(
      "inference_endpoint.port must be between 1 and 65535",
    );
  }
  return {
    hostname: requiredString(value, "hostname"),
    port: port as number,
  };
}

function parseUsage(value: unknown): TokenUsage {
  const data = value === undefined || value === null ? {} : value;
  if (!isObject(data)) {
    throw new ValidationError("usage must be an object");
  }
  return {
    inputTokens: optionalTokenCount(data.input_tokens, "usage.input_tokens"),
    outputTokens: optionalTokenCount(data.output_tokens, "usage.output_tokens"),
  };
}

function parseError(value: unknown): ErrorDetails | null {
  if (value === undefined || value === null) {
    return null;
  }
  if (!isObject(value)) {
    throw new ValidationError("error must be an object or null");
  }
  return {
    errorType: String(value.type || "AgentError"),
    message: requiredString(value, "message"),
  };
}

export function parseTelemetryEvent(payload: unknown): TelemetryEvent {
  if (!isObject(payload)) {
    throw new ValidationError("request body must be a JSON object");
  }
  if (payload.schema_version !== SCHEMA_VERSION) {
    throw new ValidationError(`schema_version must be '${SCHEMA_VERSION}'`);
  }

  const output = payload.output ?? "";
  if (typeof output !== "string") {
    throw new ValidationError("output must be a string");
  }

  return {
    eventId: requiredString(payload, "event_id"),
    sessionId: requiredString(payload, "session_id"),
    conversationId: requiredString(payload, "conversation_id"),
    channel: String(payload.channel || "console"),
    userInput: requiredString(payload, "input"),
    output,
    model: requiredString(payload, "model"),
    providerName: requiredString(payload, "provider_name"),
    endpoint: parseEndpoint(payload.inference_endpoint),
    caller: parseCaller(payload.caller),
    usage: parseUsage(payload.usage),
    finishReason: optionalString(payload.finish_reason, "finish_reason"),
    error: parseError(payload.error),
  };
}

export function requireObject(value: unknown): Record<string, unknown> {
  if (!isObject(value)) {
    throw new ValidationError("request body must be a JSON object");
  }
  return value;
}

export function requireString(
  data: Record<string, unknown>,
  name: string,
): string {
  return requiredString(data, name);
}
