/** Loads .env once and turns process environment values into typed configuration. */

import { config as loadDotenv } from "dotenv";
import { existsSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

import { ConfigurationError } from "./shared/errors.js";

const moduleDirectory = dirname(fileURLToPath(import.meta.url));
const runtimeRoot = resolve(moduleDirectory, "..");
export const PROJECT_DIR = existsSync(resolve(runtimeRoot, "package.json"))
  ? runtimeRoot
  : resolve(runtimeRoot, "..");
export const ENV_FILE = resolve(PROJECT_DIR, ".env");

export interface ServerConfig {
  host: string;
  port: number;
  apiKey?: string;
  maxRequestBytes: number;
}

export interface PurviewConfig {
  applicationId: string;
  appName: string;
  appVersion: string;
  graphBaseUrl: string;
  requestTimeoutMilliseconds: number;
  scopeCacheMilliseconds: number;
  enabled: boolean;
  failClosed: boolean;
}

export interface AgentDetailsConfig {
  agentId: string;
  agentName: string;
  agentDescription: string;
  agentBlueprintId: string;
  tenantId: string;
}

export interface ObservabilityConfig {
  enabled: boolean;
  remoteExportEnabled: boolean;
  consoleEnabled: boolean;
  useS2SEndpoint: boolean;
  exporterTimeoutMilliseconds: number;
  agent: AgentDetailsConfig;
}

export interface AppConfig {
  server: ServerConfig;
  purview: PurviewConfig;
  observability: ObservabilityConfig;
}

export function loadConfig(envFile = ENV_FILE): AppConfig {
  loadDotenv({ path: envFile, quiet: true });

  const observabilityEnabled = envBoolean("ENABLE_A365_OBSERVABILITY", true);
  return {
    server: {
      host: envText("OBS_GATEWAY_HOST", "127.0.0.1"),
      port: envInteger("OBS_GATEWAY_PORT", 4318, 1, 65_535),
      apiKey: optionalEnv("OBS_GATEWAY_API_KEY"),
      maxRequestBytes: envInteger(
        "OBS_GATEWAY_MAX_REQUEST_BYTES",
        1_048_576,
        1,
      ),
    },
    purview: {
      applicationId:
        optionalEnv("PURVIEW_APPLICATION_ID") ?? requiredEnv("AGENT_ID"),
      appName: envText("PURVIEW_APP_NAME", "Agent 365 Observability Gateway"),
      appVersion: envText("PURVIEW_APP_VERSION", "1.0"),
      graphBaseUrl: envText(
        "PURVIEW_GRAPH_BASE_URL",
        "https://graph.microsoft.com/v1.0",
      ).replace(/\/+$/, ""),
      requestTimeoutMilliseconds:
        envNumber("PURVIEW_TIMEOUT_SECONDS", 15, 0.001) * 1000,
      scopeCacheMilliseconds:
        envNumber("PURVIEW_SCOPE_CACHE_SECONDS", 3600, 0) * 1000,
      enabled: envBoolean("PURVIEW_DLP_ENABLED", true),
      failClosed: envBoolean("PURVIEW_DLP_FAIL_CLOSED", true),
    },
    observability: {
      enabled: observabilityEnabled,
      remoteExportEnabled:
        observabilityEnabled &&
        envBoolean("ENABLE_A365_OBSERVABILITY_EXPORTER", true),
      consoleEnabled: envBoolean("A365_OBSERVABILITY_CONSOLE", false),
      useS2SEndpoint: envBoolean("A365_USE_S2S_ENDPOINT", true),
      exporterTimeoutMilliseconds: envInteger(
        "A365_EXPORTER_TIMEOUT_MILLISECONDS",
        30_000,
        1,
      ),
      agent: {
        agentId: requiredEnv("AGENT365OBSERVABILITY__AGENTID"),
        agentName: requiredEnv("AGENT365OBSERVABILITY__AGENTNAME"),
        agentDescription: requiredEnv("AGENT365OBSERVABILITY__AGENTDESCRIPTION"),
        agentBlueprintId: requiredEnv(
          "AGENT365OBSERVABILITY__AGENTBLUEPRINTID",
        ),
        tenantId: requiredEnv("AGENT365OBSERVABILITY__TENANTID"),
      },
    },
  };
}

function requiredEnv(name: string): string {
  const value = optionalEnv(name);
  if (!value) {
    throw new ConfigurationError(`${name} is required`);
  }
  return value;
}

function optionalEnv(name: string): string | undefined {
  const value = process.env[name]?.trim();
  return value || undefined;
}

function envText(name: string, defaultValue: string): string {
  return optionalEnv(name) ?? defaultValue;
}

function envBoolean(name: string, defaultValue: boolean): boolean {
  const value = optionalEnv(name);
  if (value === undefined) {
    return defaultValue;
  }
  if (["1", "true", "yes", "on"].includes(value.toLowerCase())) {
    return true;
  }
  if (["0", "false", "no", "off"].includes(value.toLowerCase())) {
    return false;
  }
  throw new ConfigurationError(`${name} must be true or false`);
}

function envNumber(name: string, defaultValue: number, minimum: number): number {
  const raw = optionalEnv(name);
  const value = raw === undefined ? defaultValue : Number(raw);
  if (!Number.isFinite(value) || value < minimum) {
    throw new ConfigurationError(`${name} must be a number >= ${minimum}`);
  }
  return value;
}

function envInteger(
  name: string,
  defaultValue: number,
  minimum: number,
  maximum = Number.MAX_SAFE_INTEGER,
): number {
  const value = envNumber(name, defaultValue, minimum);
  if (!Number.isInteger(value) || value > maximum) {
    throw new ConfigurationError(
      `${name} must be an integer between ${minimum} and ${maximum}`,
    );
  }
  return value;
}
