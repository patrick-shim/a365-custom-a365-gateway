import { ValidationError } from "../shared/errors.js";
import type { JsonObject } from "../shared/types.js";

export const UPLOAD_TEXT = "uploadText";
export const DOWNLOAD_TEXT = "downloadText";
export const SUPPORTED_ACTIVITIES = [UPLOAD_TEXT, DOWNLOAD_TEXT] as const;

export type DlpActivity = (typeof SUPPORTED_ACTIVITIES)[number];
export type PolicyAction = JsonObject;

export interface DlpEvaluation {
  userId: string;
  content: string;
  activity: DlpActivity;
  conversationId: string;
  sequenceNumber: number;
  clientIp: string;
}

export interface DlpDecision {
  allowed: boolean;
  activity: DlpActivity;
  policyActions: PolicyAction[];
  protectionScopeState: string | null;
  reason: string | null;
}

export interface DlpDecisionJson {
  allowed: boolean;
  blocked: boolean;
  activity: DlpActivity;
  policy_actions: PolicyAction[];
  protection_scope_state: string | null;
  reason: string | null;
}

export interface ProtectionScopes {
  etag: string | null;
  expiresAt: number;
  executionModes: Map<DlpActivity, string>;
  policyActions: Map<DlpActivity, PolicyAction[]>;
}

export function parseDlpEvaluation(payload: unknown): DlpEvaluation {
  const data = requireObject(payload);
  const sequenceNumber = data.sequence_number;
  if (!Number.isInteger(sequenceNumber) || (sequenceNumber as number) < 0) {
    throw new ValidationError("sequence_number must be a non-negative integer");
  }

  const activity = requireString(data, "activity");
  if (!isDlpActivity(activity)) {
    throw new ValidationError(
      `activity must be one of: ${[...SUPPORTED_ACTIVITIES].sort().join(", ")}`,
    );
  }

  return {
    userId: requireString(data, "user_id"),
    content: requireString(data, "content"),
    activity,
    conversationId: requireString(data, "conversation_id"),
    sequenceNumber: sequenceNumber as number,
    clientIp: String(data.client_ip || "127.0.0.1"),
  };
}

export function serializeDlpDecision(decision: DlpDecision): DlpDecisionJson {
  return {
    allowed: decision.allowed,
    blocked: !decision.allowed,
    activity: decision.activity,
    policy_actions: decision.policyActions,
    protection_scope_state: decision.protectionScopeState,
    reason: decision.reason,
  };
}

export function createDecision(
  allowed: boolean,
  activity: DlpActivity,
  reason: string,
  policyActions: PolicyAction[] = [],
  protectionScopeState: string | null = null,
): DlpDecision {
  return { allowed, activity, policyActions, protectionScopeState, reason };
}

export function isDlpActivity(value: string): value is DlpActivity {
  return (SUPPORTED_ACTIVITIES as readonly string[]).includes(value);
}

function requireObject(value: unknown): JsonObject {
  if (!isObject(value)) {
    throw new ValidationError("request body must be a JSON object");
  }
  return value;
}

function requireString(data: JsonObject, name: string): string {
  const value = data[name];
  if (typeof value !== "string" || !value.trim()) {
    throw new ValidationError(`${name} must be a non-empty string`);
  }
  return value;
}

export function isObject(value: unknown): value is JsonObject {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}
