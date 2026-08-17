import type { ServerResponse } from "node:http";

export function sendJson(
  response: ServerResponse,
  status: number,
  payload: object,
): void {
  const body = Buffer.from(JSON.stringify(payload), "utf8");
  response.writeHead(status, {
    "Content-Type": "application/json",
    "Content-Length": body.length,
  });
  response.end(body);
}
