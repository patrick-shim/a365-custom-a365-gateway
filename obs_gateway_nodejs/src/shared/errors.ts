/** Errors that cross feature boundaries inside the gateway. */

export class ConfigurationError extends Error {
  constructor(message: string, options?: ErrorOptions) {
    super(message, options);
    this.name = "ConfigurationError";
  }
}

export class ValidationError extends Error {
  constructor(message: string, options?: ErrorOptions) {
    super(message, options);
    this.name = "ValidationError";
  }
}

export class PurviewDlpError extends Error {
  constructor(message: string, options?: ErrorOptions) {
    super(message, options);
    this.name = "PurviewDlpError";
  }
}

export class GraphTimeoutError extends PurviewDlpError {
  constructor(operation: string, timeoutMilliseconds: number, options?: ErrorOptions) {
    super(
      `Microsoft Graph ${operation} timed out after ${timeoutMilliseconds} ms`,
      options,
    );
    this.name = "GraphTimeoutError";
  }
}

export class GraphHttpError extends PurviewDlpError {
  constructor(
    readonly operation: string,
    readonly status: number,
    readonly responseBody: string,
  ) {
    super(`Microsoft Graph ${operation} returned HTTP ${status}: ${responseBody}`);
    this.name = "GraphHttpError";
  }
}

export class GraphResponseError extends PurviewDlpError {
  constructor(operation: string, options?: ErrorOptions) {
    super(`Microsoft Graph ${operation} returned an unexpected response`, options);
    this.name = "GraphResponseError";
  }
}

export function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}
