/** Converts one validated inference event into Agent 365 OpenTelemetry spans. */

import {
  A365SpanProcessor,
  Agent365Exporter as MicrosoftAgent365Exporter,
  BaggageBuilder,
  InferenceOperationType,
  InferenceScope,
  InvokeAgentScope,
  type AgentDetails,
  type A365Request,
  type CallerDetails,
  type InferenceDetails,
  type ServiceEndpoint,
  type UserDetails,
} from "@microsoft/opentelemetry";
import { NodeSDK } from "@opentelemetry/sdk-node";
import {
  ConsoleSpanExporter,
  SimpleSpanProcessor,
  type SpanProcessor,
} from "@opentelemetry/sdk-trace-base";

import type { AgentTokenProvider } from "../auth/token-provider.js";
import type { ObservabilityConfig } from "../config.js";
import type { TelemetryEvent } from "./telemetry-event.js";

export interface TelemetryExporter {
  export(event: TelemetryEvent): Promise<string>;
  flush(): Promise<void>;
  shutdown(): Promise<void>;
}

export async function createTelemetryExporter(
  config: ObservabilityConfig,
  tokens: AgentTokenProvider,
): Promise<TelemetryExporter> {
  const processors: SpanProcessor[] = [];
  if (config.enabled) {
    processors.push(new A365SpanProcessor());
  }
  if (config.remoteExportEnabled) {
    const microsoftExporter = new MicrosoftAgent365Exporter({
      tokenResolver: (agentId, tenantId) =>
        tokens.resolveObservabilityToken(agentId, tenantId),
      useS2SEndpoint: config.useS2SEndpoint,
      scheduledDelayMilliseconds: 1000,
      exporterTimeoutMilliseconds: config.exporterTimeoutMilliseconds,
    });
    processors.push(new SimpleSpanProcessor(microsoftExporter));
  }
  if (config.consoleEnabled) {
    processors.push(new SimpleSpanProcessor(new ConsoleSpanExporter()));
  }

  const sdk = processors.length > 0 ? new NodeSDK({ spanProcessors: processors }) : null;
  const exporter = new Agent365TelemetryExporter(
    config,
    tokens,
    processors,
    sdk,
  );
  if (config.remoteExportEnabled) {
    // The Microsoft exporter uses a synchronous resolver, so seed its cache
    // before the first span can be emitted.
    await tokens.refreshObservabilityToken();
  }
  sdk?.start();
  return exporter;
}

class Agent365TelemetryExporter implements TelemetryExporter {
  private readonly agentDetails: AgentDetails;

  constructor(
    private readonly config: ObservabilityConfig,
    private readonly tokens: AgentTokenProvider,
    private readonly processors: SpanProcessor[],
    private readonly sdk: NodeSDK | null,
  ) {
    this.agentDetails = config.agent;
  }

  async export(event: TelemetryEvent): Promise<string> {
    if (this.config.remoteExportEnabled) {
      await this.tokens.refreshObservabilityToken();
    }

    const userDetails: UserDetails = {
      userId: event.caller.userId,
      userEmail: event.caller.email ?? undefined,
      userName: event.caller.name ?? undefined,
      callerClientIp: event.caller.clientIp,
    };
    const callerDetails: CallerDetails = { userDetails };
    const endpoint: ServiceEndpoint = {
      host: event.endpoint.hostname,
      port: event.endpoint.port,
    };
    const request: A365Request = {
      content: event.userInput,
      sessionId: event.sessionId,
      conversationId: event.conversationId,
      channel: { name: event.channel },
    };
    const inferenceDetails: InferenceDetails = {
      operationName: InferenceOperationType.CHAT,
      model: event.model,
      providerName: event.providerName,
      endpoint,
    };
    const recordedError = event.error
      ? new Error(`${event.error.errorType}: ${event.error.message}`)
      : null;

    const baggage = new BaggageBuilder()
      .tenantId(this.agentDetails.tenantId)
      .agentId(this.agentDetails.agentId)
      .agentName(this.agentDetails.agentName)
      .agentDescription(this.agentDetails.agentDescription)
      .agentBlueprintId(this.agentDetails.agentBlueprintId)
      .conversationId(event.conversationId)
      .sessionId(event.sessionId)
      .channelName(event.channel)
      .userId(event.caller.userId)
      .userEmail(event.caller.email)
      .userName(event.caller.name)
      .callerClientIp(event.caller.clientIp)
      .invokeAgentServer(endpoint.host, endpoint.port)
      .build();

    await baggage.run(async () => {
      const invokeScope = InvokeAgentScope.start(
        request,
        { endpoint },
        this.agentDetails,
        callerDetails,
      );
      try {
        await invokeScope.withActiveSpanAsync(async () => {
          invokeScope.recordInputMessages([event.userInput]);
          await this.recordInferenceSpan(
            event,
            request,
            inferenceDetails,
            userDetails,
            recordedError,
          );
          if (event.output) invokeScope.recordOutputMessages([event.output]);
          if (recordedError) invokeScope.recordError(recordedError);
        });
      } finally {
        invokeScope.dispose();
      }
    });

    await this.flush();
    return event.eventId;
  }

  async flush(): Promise<void> {
    await Promise.all(this.processors.map((processor) => processor.forceFlush()));
  }

  async shutdown(): Promise<void> {
    await this.sdk?.shutdown();
  }

  private async recordInferenceSpan(
    event: TelemetryEvent,
    request: A365Request,
    inferenceDetails: InferenceDetails,
    userDetails: UserDetails,
    recordedError: Error | null,
  ): Promise<void> {
    const scope = InferenceScope.start(
      request,
      inferenceDetails,
      this.agentDetails,
      userDetails,
    );
    try {
      await scope.withActiveSpanAsync(async () => {
        scope.recordInputMessages([event.userInput]);
        if (event.output) scope.recordOutputMessages([event.output]);
        if (event.usage.inputTokens !== null) {
          scope.recordInputTokens(event.usage.inputTokens);
        }
        if (event.usage.outputTokens !== null) {
          scope.recordOutputTokens(event.usage.outputTokens);
        }
        if (event.finishReason) scope.recordFinishReasons([event.finishReason]);
        if (recordedError) scope.recordError(recordedError);
      });
    } finally {
      scope.dispose();
    }
  }
}
