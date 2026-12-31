import { MarkFailedRequestSchema } from "@nocturne/api-client/schemas";

export function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

/** `source[name]` of a value of any shape. */
export const field = (source: unknown, name: string): unknown =>
  typeof source === "object" && source !== null ? Reflect.get(source, name) : undefined;

/** An error and what it wraps, from the outside in. */
export function errorChain(error: unknown): unknown[] {
  const chain = new Set<unknown>();
  for (let at = error; at !== undefined && at !== null && !chain.has(at);) {
    chain.add(at);
    at = field(at, "originalError") ?? field(at, "original") ?? field(at, "cause");
  }
  return [...chain];
}

/** An error with its stack, and each error that it wraps. */
export function errorText(error: unknown): string {
  return errorChain(error)
    .map((e) => (e instanceof Error && e.stack) || errorMessage(e))
    .join("\ncaused by ");
}

const failureMaxLength = MarkFailedRequestSchema.shape.error.unwrap().maxLength;

export function fitFailureError(error: string): string {
  if (failureMaxLength === null) throw new Error("MarkFailedRequest.error has no maximum length");
  if (error.length <= failureMaxLength) return error;
  const cut = error.charCodeAt(failureMaxLength - 1);
  return error.slice(0, cut >= 0xd800 && cut <= 0xdbff ? failureMaxLength - 1 : failureMaxLength);
}
