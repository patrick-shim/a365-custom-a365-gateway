import assert from "node:assert/strict";
import type { AddressInfo } from "node:net";
import test from "node:test";

import { createGatewayServer } from "../src/http/server.js";
import type { DlpEvaluator } from "../src/purview/dlp-service.js";
import type {
  DlpDecision,
  DlpEvaluation,
} from "../src/purview/dlp-types.js";
import type { TelemetryExporter } from "../src/telemetry/telemetry-exporter.js";
import type { TelemetryEvent } from "../src/telemetry/telemetry-event.js";

class FakeExporter implements TelemetryExporter {
  events: TelemetryEvent[] = [];

  async export(event: TelemetryEvent): Promise<string> {
    this.events.push(event);
    return event.eventId;
  }
  async flush(): Promise<void> {}
  async shutdown(): Promise<void> {}
}

class FakeDlp implements DlpEvaluator {
  readonly enabled = true;

  async evaluate(input: DlpEvaluation): Promise<DlpDecision> {
    return {
      allowed: false,
      activity: input.activity,
      policyActions: [{ action: "restrictAccess", restrictionAction: "block" }],
      protectionScopeState: "notModified",
      reason: "Purview policy requires blocking",
    };
  }
}

test("matches the Python gateway HTTP contract", async (context) => {
  const exporter = new FakeExporter();
  const server = createGatewayServer({
    exporter,
    dlp: new FakeDlp(),
    apiKey: "gateway-secret",
  });
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  context.after(() => new Promise<void>((resolve) => server.close(() => resolve())));
  const address = server.address() as AddressInfo;
  const baseUrl = `http://127.0.0.1:${address.port}`;

  const health = await fetch(`${baseUrl}/health`);
  assert.equal(health.status, 200);
  assert.deepEqual(await health.json(), {
    status: "ok",
    purview_dlp_enabled: true,
  });

  const unauthorized = await postJson(`${baseUrl}/v1/telemetry`, {}, "wrong");
  assert.equal(unauthorized.status, 401);

  const telemetry = await postJson(
    `${baseUrl}/v1/telemetry`,
    validTelemetryPayload(),
    "gateway-secret",
  );
  assert.equal(telemetry.status, 202);
  assert.deepEqual(await telemetry.json(), {
    status: "exported",
    event_id: "event-1",
  });
  assert.equal(exporter.events.length, 1);

  const dlp = await postJson(
    `${baseUrl}/v1/dlp/evaluate`,
    {
      user_id: "user-1",
      content: "synthetic content",
      activity: "uploadText",
      conversation_id: "conversation-1",
      sequence_number: 0,
      client_ip: "127.0.0.1",
    },
    "gateway-secret",
  );
  assert.equal(dlp.status, 200);
  const decision = (await dlp.json()) as Record<string, unknown>;
  assert.equal(decision.allowed, false);
  assert.equal(decision.blocked, true);

  const invalid = await postJson(
    `${baseUrl}/v1/dlp/evaluate`,
    { sequence_number: -1 },
    "gateway-secret",
  );
  assert.equal(invalid.status, 400);
});

function postJson(url: string, body: unknown, key: string): Promise<Response> {
  return fetch(url, {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      Authorization: `Bearer ${key}`,
    },
    body: JSON.stringify(body),
  });
}

function validTelemetryPayload(): Record<string, unknown> {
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
    caller: { id: "user-1", client_ip: "127.0.0.1" },
    usage: { input_tokens: 5, output_tokens: 2 },
    finish_reason: "stop",
  };
}
