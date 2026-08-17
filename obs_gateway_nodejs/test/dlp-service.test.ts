import assert from "node:assert/strict";
import test from "node:test";

import type { PurviewConfig } from "../src/config.js";
import { DlpService } from "../src/purview/dlp-service.js";
import type { DlpEvaluation } from "../src/purview/dlp-types.js";
import { PurviewGraphClient } from "../src/purview/purview-graph-client.js";
import {
  GraphTimeoutError,
  PurviewDlpError,
} from "../src/shared/errors.js";

test("computes scopes and enforces an inline block response", async () => {
  const calls: Array<{ url: string; init?: RequestInit }> = [];
  const service = createService(async (input, init) => {
    const url = String(input);
    calls.push({ url, init });
    if (url.endsWith("/protectionScopes/compute")) {
      return scopeResponse();
    }
    return new Response(
      JSON.stringify({
        protectionScopeState: "notModified",
        policyActions: [
          { action: "restrictAccess", restrictionAction: "block" },
        ],
      }),
      { status: 200 },
    );
  });

  const decision = await service.evaluate(evaluation());

  assert.equal(decision.allowed, false);
  assert.equal(decision.reason, "Purview policy requires blocking");
  assert.equal(calls.length, 2);
  assert.equal(
    new Headers(calls[1]?.init?.headers).get("If-None-Match"),
    '"policy-v1"',
  );
  const processBody = JSON.parse(String(calls[1]?.init?.body));
  assert.equal(
    processBody.contentToProcess.protectedAppMetadata.applicationLocation.value,
    "blueprint-app-id",
  );
});

test("reuses cached scopes for later evaluations by the same user", async () => {
  let scopeCalls = 0;
  const service = createService(async (input) => {
    if (String(input).endsWith("/protectionScopes/compute")) {
      scopeCalls += 1;
      return scopeResponse();
    }
    return new Response(JSON.stringify({ policyActions: [] }), { status: 200 });
  });

  await service.evaluate(evaluation());
  await service.evaluate(evaluation({ sequenceNumber: 1 }));
  assert.equal(scopeCalls, 1);
});

test("fails closed when Microsoft Graph cannot be reached", async () => {
  const service = createService(async () => {
    throw new Error("network unavailable");
  });
  await assert.rejects(() => service.evaluate(evaluation()), PurviewDlpError);
});

test("fails open when explicitly configured", async () => {
  const service = createService(
    async () => {
      throw new Error("network unavailable");
    },
    { failClosed: false },
  );
  const decision = await service.evaluate(evaluation());
  assert.equal(decision.allowed, true);
  assert.match(decision.reason ?? "", /failed open/);
});

test("reports Graph timeouts as a specific error", async () => {
  const timeout = new DOMException("timed out", "TimeoutError");
  const service = createService(async () => {
    throw timeout;
  });
  await assert.rejects(() => service.evaluate(evaluation()), GraphTimeoutError);
});

function createService(
  fetchImpl: typeof fetch,
  overrides: Partial<PurviewConfig> = {},
): DlpService {
  const config: PurviewConfig = {
    applicationId: "blueprint-app-id",
    appName: "Test Gateway",
    appVersion: "1.0",
    graphBaseUrl: "https://graph.microsoft.com/v1.0",
    requestTimeoutMilliseconds: 1_000,
    scopeCacheMilliseconds: 3_600_000,
    enabled: true,
    failClosed: true,
    ...overrides,
  };
  const graph = new PurviewGraphClient(
    config,
    async () => "test-token",
    fetchImpl,
  );
  return new DlpService(config, graph);
}

function evaluation(overrides: Partial<DlpEvaluation> = {}): DlpEvaluation {
  return {
    userId: "user@example.com",
    content: "synthetic card number",
    activity: "uploadText",
    conversationId: "conversation-1",
    sequenceNumber: 0,
    clientIp: "127.0.0.1",
    ...overrides,
  };
}

function scopeResponse(): Response {
  return new Response(
    JSON.stringify({
      value: [
        {
          activities: "uploadText,downloadText",
          executionMode: "evaluateInline",
          policyActions: [],
        },
      ],
    }),
    { status: 200, headers: { ETag: '"policy-v1"' } },
  );
}
