import { ApiException } from "@nocturne/api-client";
import { isRecord } from "./guards";

/**
 * The generated client throws the parsed body of a response it has a type for (ProblemDetails,
 * OAuthError) as a plain object, and an ApiException only for an untyped one.
 */
export interface ServerError {
  status: number | null;
  body: Record<string, unknown> | null;
}

export function serverError(error: unknown): ServerError | null {
  if (ApiException.isApiException(error)) {
    return {
      status: error.status,
      body: isRecord(error.result) ? error.result : parseBody(error.response),
    };
  }
  if (error instanceof Error || !isRecord(error)) return null;
  return { status: typeof error.status === "number" ? error.status : null, body: error };
}

function parseBody(text: string | undefined): Record<string, unknown> | null {
  if (!text) return null;
  try {
    const value: unknown = JSON.parse(text);
    return isRecord(value) ? value : null;
  } catch {
    return null;
  }
}
