/** Small HTTP adapter for authenticated Microsoft Graph POST requests. */

import { randomUUID } from "node:crypto";

import type { PurviewConfig } from "../config.js";
import {
  GraphHttpError,
  GraphResponseError,
  GraphTimeoutError,
  PurviewDlpError,
  errorMessage,
} from "../shared/errors.js";
import type { JsonObject } from "../shared/types.js";
import { isObject } from "./dlp-types.js";

export interface GraphResponse {
  body: JsonObject;
  headers: Headers;
  status: number;
}

export type AccessTokenProvider = () => Promise<string>;
export type Fetch = typeof globalThis.fetch;

export class PurviewGraphClient {
  constructor(
    private readonly config: Pick<
      PurviewConfig,
      "graphBaseUrl" | "requestTimeoutMilliseconds"
    >,
    private readonly tokenProvider: AccessTokenProvider,
    private readonly fetchImpl: Fetch = globalThis.fetch,
  ) {}

  async postJson(
    operation: string,
    path: string,
    body: JsonObject,
    extraHeaders: Record<string, string> = {},
  ): Promise<GraphResponse> {
    let response: Response;
    try {
      const accessToken = await this.tokenProvider();
      response = await this.fetchImpl(`${this.config.graphBaseUrl}${path}`, {
        method: "POST",
        headers: {
          Authorization: `Bearer ${accessToken}`,
          "Content-Type": "application/json",
          "Client-Request-Id": randomUUID(),
          ...extraHeaders,
        },
        body: JSON.stringify(body),
        signal: AbortSignal.timeout(this.config.requestTimeoutMilliseconds),
      });
    } catch (error) {
      if (isTimeout(error)) {
        throw new GraphTimeoutError(
          operation,
          this.config.requestTimeoutMilliseconds,
          { cause: error },
        );
      }
      if (error instanceof PurviewDlpError) {
        throw error;
      }
      throw new PurviewDlpError(
        `Cannot reach Microsoft Graph during ${operation}: ${errorMessage(error)}`,
        { cause: error },
      );
    }

    const text = await response.text();
    if (!response.ok) {
      throw new GraphHttpError(operation, response.status, text);
    }

    let parsed: unknown = {};
    if (text) {
      try {
        parsed = JSON.parse(text);
      } catch (error) {
        throw new GraphResponseError(operation, { cause: error });
      }
    }
    if (!isObject(parsed)) {
      throw new GraphResponseError(operation);
    }
    return { body: parsed, headers: response.headers, status: response.status };
  }
}

function isTimeout(error: unknown): boolean {
  return error instanceof Error && error.name === "TimeoutError";
}
