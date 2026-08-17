import { timingSafeEqual } from "node:crypto";
import type { IncomingMessage } from "node:http";

import { ValidationError } from "../shared/errors.js";

export async function readJsonBody(
  request: IncomingMessage,
  maxRequestBytes: number,
): Promise<unknown> {
  const contentType = request.headers["content-type"]?.split(";", 1)[0]?.trim();
  if (contentType !== "application/json") {
    throw new ValidationError("Content-Type must be application/json");
  }

  const contentLength = Number(request.headers["content-length"] ?? "0");
  if (!Number.isInteger(contentLength)) {
    throw new ValidationError("invalid Content-Length");
  }
  if (contentLength <= 0 || contentLength > maxRequestBytes) {
    throw new ValidationError(
      `request body must be between 1 and ${maxRequestBytes} bytes`,
    );
  }

  const chunks: Buffer[] = [];
  let received = 0;
  for await (const chunk of request) {
    const buffer = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
    received += buffer.length;
    if (received > maxRequestBytes) {
      throw new ValidationError(
        `request body must be between 1 and ${maxRequestBytes} bytes`,
      );
    }
    chunks.push(buffer);
  }

  try {
    return JSON.parse(Buffer.concat(chunks).toString("utf8"));
  } catch (error) {
    throw new ValidationError("request body must contain valid JSON", {
      cause: error,
    });
  }
}

export function isAuthorized(
  request: IncomingMessage,
  expectedApiKey?: string,
): boolean {
  if (!expectedApiKey) return true;
  const expected = Buffer.from(`Bearer ${expectedApiKey}`);
  const supplied = Buffer.from(request.headers.authorization ?? "");
  return supplied.length === expected.length && timingSafeEqual(supplied, expected);
}
