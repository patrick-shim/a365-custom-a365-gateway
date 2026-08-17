import assert from "node:assert/strict";
import test from "node:test";

import {
  parseTelemetryEvent,
  ValidationError,
} from "../src/telemetry/telemetry-event.js";

function validPayload(): Record<string, unknown> {
  return {
    schema_version: "1.0",
    event_id: "event-1",
    session_id: "session-1",
    conversation_id: "conversation-1",
    channel: "console",
    input: "hello",
    output: "hi",
    model: "gpt-4.1",
    provider_name: "azure-openai",
    inference_endpoint: { hostname: "example.openai.azure.com", port: 443 },
    caller: {
      id: "user-1",
      email: null,
      name: "Test User",
      client_ip: "127.0.0.1",
    },
    usage: { input_tokens: 5, output_tokens: 2 },
    finish_reason: "stop",
  };
}

test("parses the Python agent telemetry contract", () => {
  const event = parseTelemetryEvent(validPayload());
  assert.equal(event.eventId, "event-1");
  assert.equal(event.caller.userId, "user-1");
  assert.equal(event.endpoint.port, 443);
  assert.equal(event.usage.inputTokens, 5);
});

test("rejects unsupported schema versions", () => {
  const payload = validPayload();
  payload.schema_version = "2.0";
  assert.throws(
    () => parseTelemetryEvent(payload),
    (error: unknown) =>
      error instanceof ValidationError &&
      error.message === "schema_version must be '1.0'",
  );
});

test("rejects negative token counts and invalid ports", () => {
  const badUsage = validPayload();
  badUsage.usage = { input_tokens: -1 };
  assert.throws(() => parseTelemetryEvent(badUsage), ValidationError);

  const badPort = validPayload();
  badPort.inference_endpoint = { hostname: "example.com", port: 70_000 };
  assert.throws(() => parseTelemetryEvent(badPort), ValidationError);
});
