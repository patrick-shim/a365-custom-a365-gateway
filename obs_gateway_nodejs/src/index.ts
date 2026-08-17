/** Application composition root: configuration -> dependencies -> HTTP server. */

import { type Server } from "node:http";
import { pathToFileURL } from "node:url";

import { createAgentTokenProvider } from "./auth/token-provider.js";
import { loadConfig } from "./config.js";
import { createGatewayServer } from "./http/server.js";
import { DlpService } from "./purview/dlp-service.js";
import { PurviewGraphClient } from "./purview/purview-graph-client.js";
import { errorMessage } from "./shared/errors.js";
import { createTelemetryExporter } from "./telemetry/telemetry-exporter.js";

export async function startApplication(): Promise<Server> {
  const config = loadConfig();
  const tokens = await createAgentTokenProvider(config.observability.agent);
  const exporter = await createTelemetryExporter(config.observability, tokens);
  const graph = new PurviewGraphClient(
    config.purview,
    () => tokens.getGraphAccessToken(),
  );
  const dlp = new DlpService(config.purview, graph);
  const server = createGatewayServer({
    exporter,
    dlp,
    apiKey: config.server.apiKey,
    maxRequestBytes: config.server.maxRequestBytes,
  });

  await listen(server, config.server.port, config.server.host);
  console.log(
    `Agent 365 observability gateway listening on ` +
      `http://${config.server.host}:${config.server.port}`,
  );
  console.log(`Purview DLP enabled: ${dlp.enabled}`);
  console.log("DLP endpoint: POST /v1/dlp/evaluate");
  console.log("Telemetry endpoint: POST /v1/telemetry");

  installShutdownHandlers(server, () => exporter.shutdown());
  return server;
}

function listen(server: Server, port: number, host: string): Promise<void> {
  return new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(port, host, () => {
      server.off("error", reject);
      resolve();
    });
  });
}

function installShutdownHandlers(
  server: Server,
  shutdownDependencies: () => Promise<void>,
): void {
  let stopping = false;
  const stop = async (): Promise<void> => {
    if (stopping) return;
    stopping = true;
    console.log("\nStopping observability gateway.");
    await new Promise<void>((resolve) => server.close(() => resolve()));
    await shutdownDependencies();
  };
  process.once("SIGINT", () => void stop());
  process.once("SIGTERM", () => void stop());
}

async function main(): Promise<void> {
  try {
    await startApplication();
  } catch (error) {
    console.error(`Gateway failed: ${errorMessage(error)}`);
    process.exitCode = 1;
  }
}

const entryPoint = process.argv[1] ? pathToFileURL(process.argv[1]).href : "";
if (import.meta.url === entryPoint) {
  await main();
}
