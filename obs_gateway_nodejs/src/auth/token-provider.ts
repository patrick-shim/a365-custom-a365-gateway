/** Agent 365 token acquisition shared by telemetry export and Purview Graph. */

import { ConfidentialClientApplication } from "@azure/msal-node";
import type { AuthProvider } from "@microsoft/agents-hosting";

import type { AgentDetailsConfig } from "../config.js";

export const OBSERVABILITY_SCOPE =
  "api://9b975845-388f-4429-889e-eab1ef63949c/.default";
export const MICROSOFT_GRAPH_SCOPE = "https://graph.microsoft.com/.default";

export interface AgentTokenProvider {
  getGraphAccessToken(): Promise<string>;
  refreshObservabilityToken(): Promise<void>;
  resolveObservabilityToken(agentId: string, tenantId: string): string | null;
}

export async function createAgentTokenProvider(
  agent: AgentDetailsConfig,
): Promise<AgentTokenProvider> {
  // The hosting package reads connection settings from process.env, so this
  // factory must only be called after loadConfig() has loaded the .env file.
  const { loadAuthConfigFromEnv, MsalConnectionManager } = await import(
    "@microsoft/agents-hosting"
  );
  const authConfig = loadAuthConfigFromEnv("SERVICE_CONNECTION");
  const manager = new MsalConnectionManager(
    authConfig.connections,
    authConfig.connectionsMap,
    authConfig,
  );
  return new MsalAgentTokenProvider(
    manager.getConnection("SERVICE_CONNECTION"),
    agent,
  );
}

class MsalAgentTokenProvider implements AgentTokenProvider {
  private readonly tokenCache = new Map<string, string>();
  private tokenQueue: Promise<void> = Promise.resolve();

  constructor(
    private readonly connection: AuthProvider,
    private readonly agent: AgentDetailsConfig,
  ) {}

  getGraphAccessToken(): Promise<string> {
    return this.acquireAccessToken(MICROSOFT_GRAPH_SCOPE);
  }

  async refreshObservabilityToken(): Promise<void> {
    await this.acquireAccessToken(OBSERVABILITY_SCOPE);
  }

  resolveObservabilityToken(agentId: string, tenantId: string): string | null {
    return this.tokenCache.get(this.tokenKey(agentId, tenantId, OBSERVABILITY_SCOPE)) ?? null;
  }

  private acquireAccessToken(scope: string): Promise<string> {
    // Serialize assertion exchange because the underlying agentic connection
    // can be called by telemetry and DLP at the same time.
    const result = this.tokenQueue.then(() =>
      this.acquireAccessTokenUnlocked(scope),
    );
    this.tokenQueue = result.then(
      () => undefined,
      () => undefined,
    );
    return result;
  }

  private async acquireAccessTokenUnlocked(scope: string): Promise<string> {
    const { agentId, tenantId } = this.agent;
    const agenticToken = await this.connection.getAgenticApplicationToken(
      tenantId,
      agentId,
    );
    if (!agenticToken) {
      throw new Error("Unable to acquire the Agent 365 application token");
    }

    const app = new ConfidentialClientApplication({
      auth: {
        clientId: agentId,
        authority: `https://login.microsoftonline.com/${tenantId}`,
        clientAssertion: async () => agenticToken,
      },
    });
    const result = await app.acquireTokenByClientCredential({ scopes: [scope] });
    if (!result?.accessToken) {
      throw new Error("Unable to acquire the Agent 365 scoped access token");
    }

    this.tokenCache.set(
      this.tokenKey(agentId, tenantId, scope),
      result.accessToken,
    );
    return result.accessToken;
  }

  private tokenKey(agentId: string, tenantId: string, scope: string): string {
    return `${agentId}:${tenantId}:${scope}`;
  }
}
