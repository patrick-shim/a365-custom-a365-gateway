/** Applies Microsoft Purview DLP policy using protection scopes from Graph. */

import { randomUUID } from "node:crypto";
import { release, type } from "node:os";

import type { PurviewConfig } from "../config.js";
import { PurviewDlpError, errorMessage } from "../shared/errors.js";
import type { JsonObject } from "../shared/types.js";
import {
  DOWNLOAD_TEXT,
  SUPPORTED_ACTIVITIES,
  UPLOAD_TEXT,
  createDecision,
  isDlpActivity,
  isObject,
  type DlpDecision,
  type DlpEvaluation,
  type PolicyAction,
  type ProtectionScopes,
} from "./dlp-types.js";
import { PurviewGraphClient } from "./purview-graph-client.js";

export interface DlpEvaluator {
  readonly enabled: boolean;
  evaluate(input: DlpEvaluation): Promise<DlpDecision>;
}

export class DlpService implements DlpEvaluator {
  readonly enabled: boolean;

  private readonly scopeCache = new Map<string, ProtectionScopes>();
  private readonly inFlightScopeRequests = new Map<
    string,
    Promise<ProtectionScopes>
  >();

  constructor(
    private readonly config: PurviewConfig,
    private readonly graph: PurviewGraphClient,
  ) {
    this.enabled = config.enabled;
  }

  /**
   * Evaluation flow:
   * 1. Load or compute the user's protection scopes.
   * 2. Honor scope-level block actions before sending content.
   * 3. Ask Graph for an inline decision when the activity is in scope.
   * 4. Refresh stale scopes once when Graph reports that they changed.
   */
  async evaluate(input: DlpEvaluation): Promise<DlpDecision> {
    if (!isDlpActivity(input.activity)) {
      throw new TypeError(
        `activity must be one of: ${[...SUPPORTED_ACTIVITIES].sort().join(", ")}`,
      );
    }
    if (!this.enabled) {
      return createDecision(true, input.activity, "Purview DLP is disabled");
    }

    try {
      const scopes = await this.getProtectionScopes(input.userId);
      const mode = scopes.executionModes.get(input.activity);
      const scopeActions = scopes.policyActions.get(input.activity) ?? [];

      if (containsBlockAction(scopeActions)) {
        return createDecision(
          false,
          input.activity,
          "Purview protection scope requires blocking",
          scopeActions,
        );
      }
      if (mode === undefined) {
        return createDecision(
          true,
          input.activity,
          "No Purview protection scope applies",
        );
      }

      const decision = await this.processContent(input, scopes);
      if (decision.protectionScopeState === "modified") {
        const refreshed = await this.getProtectionScopes(input.userId, true);
        return this.processContent(input, refreshed);
      }
      return decision;
    } catch (error) {
      if (this.config.failClosed) {
        if (error instanceof PurviewDlpError) {
          throw error;
        }
        throw new PurviewDlpError(
          `Purview DLP evaluation failed; activity blocked: ${errorMessage(error)}`,
          { cause: error },
        );
      }
      return createDecision(
        true,
        input.activity,
        `Purview evaluation failed open: ${errorMessage(error)}`,
      );
    }
  }

  private async getProtectionScopes(
    userId: string,
    force = false,
  ): Promise<ProtectionScopes> {
    const cached = this.scopeCache.get(userId);
    if (!force && cached && cached.expiresAt > Date.now()) {
      return cached;
    }

    // Concurrent requests for one user share the same Graph call.
    const requestKey = `${userId}:${force ? "force" : "normal"}`;
    const inFlight = this.inFlightScopeRequests.get(requestKey);
    if (inFlight) {
      return inFlight;
    }

    const request = this.computeProtectionScopes(userId);
    this.inFlightScopeRequests.set(requestKey, request);
    try {
      return await request;
    } finally {
      this.inFlightScopeRequests.delete(requestKey);
    }
  }

  private async computeProtectionScopes(userId: string): Promise<ProtectionScopes> {
    const response = await this.graph.postJson(
      "computeProtectionScopes",
      `/users/${encodeURIComponent(userId)}/dataSecurityAndGovernance/protectionScopes/compute`,
      {
        activities: `${UPLOAD_TEXT},${DOWNLOAD_TEXT}`,
        locations: [
          {
            "@odata.type": "microsoft.graph.policyLocationApplication",
            value: this.config.applicationId,
          },
        ],
        integratedAppMetadata: this.appMetadata(),
      },
    );

    const executionModes = new Map<
      (typeof SUPPORTED_ACTIVITIES)[number],
      string
    >();
    const policyActions = new Map<
      (typeof SUPPORTED_ACTIVITIES)[number],
      PolicyAction[]
    >();
    const scopes = Array.isArray(response.body.value) ? response.body.value : [];
    for (const rawScope of scopes) {
      if (!isObject(rawScope)) continue;
      const mode = String(rawScope.executionMode);
      const actions = Array.isArray(rawScope.policyActions)
        ? rawScope.policyActions.filter(isObject)
        : [];
      for (const value of String(rawScope.activities ?? "").split(",")) {
        const activity = value.trim();
        if (!isDlpActivity(activity)) continue;
        if (mode === "evaluateInline" || !executionModes.has(activity)) {
          executionModes.set(activity, mode);
        }
        policyActions.set(activity, [
          ...(policyActions.get(activity) ?? []),
          ...actions,
        ]);
      }
    }

    const result: ProtectionScopes = {
      etag: response.headers.get("etag"),
      expiresAt: Date.now() + this.config.scopeCacheMilliseconds,
      executionModes,
      policyActions,
    };
    this.scopeCache.set(userId, result);
    return result;
  }

  private async processContent(
    input: DlpEvaluation,
    scopes: ProtectionScopes,
  ): Promise<DlpDecision> {
    const now = new Date().toISOString();
    const response = await this.graph.postJson(
      "processContent",
      `/users/${encodeURIComponent(input.userId)}/dataSecurityAndGovernance/processContent`,
      {
        contentToProcess: {
          contentEntries: [
            {
              "@odata.type": "microsoft.graph.processConversationMetadata",
              identifier: randomUUID(),
              content: {
                "@odata.type": "microsoft.graph.textContent",
                data: input.content,
              },
              name: `${this.config.appName} ${input.activity}`,
              correlationId: input.conversationId,
              sequenceNumber: input.sequenceNumber,
              isTruncated: false,
              createdDateTime: now,
              modifiedDateTime: now,
            },
          ],
          activityMetadata: { activity: input.activity },
          deviceMetadata: {
            deviceType: "Unmanaged",
            operatingSystemSpecifications: {
              operatingSystemPlatform: type(),
              operatingSystemVersion: release(),
            },
            ipAddress: input.clientIp,
          },
          protectedAppMetadata: {
            ...this.appMetadata(),
            applicationLocation: {
              "@odata.type": "microsoft.graph.policyLocationApplication",
              value: this.config.applicationId,
            },
          },
          integratedAppMetadata: this.appMetadata(),
        },
      },
      scopes.etag ? { "If-None-Match": scopes.etag } : undefined,
    );

    const mode = scopes.executionModes.get(input.activity);
    if ([202, 204].includes(response.status) && mode === "evaluateInline") {
      throw new PurviewDlpError(
        "Purview returned no inline policy decision; activity blocked",
      );
    }

    const actions = Array.isArray(response.body.policyActions)
      ? response.body.policyActions.filter(isObject)
      : [];
    const blocked = containsBlockAction(actions);
    return createDecision(
      !blocked,
      input.activity,
      blocked
        ? "Purview policy requires blocking"
        : "Purview policy evaluation allowed the activity",
      actions,
      typeof response.body.protectionScopeState === "string"
        ? response.body.protectionScopeState
        : null,
    );
  }

  private appMetadata(): JsonObject {
    return { name: this.config.appName, version: this.config.appVersion };
  }
}

function containsBlockAction(actions: PolicyAction[]): boolean {
  return actions.some(
    (action) =>
      String(action.action ?? "").toLowerCase() === "restrictaccess" &&
      String(action.restrictionAction ?? "").toLowerCase() === "block",
  );
}
