import { MarkFailedRequestSchema } from "@nocturne/api-client/schemas";

export function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

const failureMaxLength = MarkFailedRequestSchema.shape.error.unwrap().maxLength;

export function fitFailureError(error: string): string {
  if (failureMaxLength === null)
    throw new Error("MarkFailedRequest.error has no maximum length");
  if (error.length <= failureMaxLength) return error;
  const cut = error.charCodeAt(failureMaxLength - 1);
  return error.slice(
    0,
    cut >= 0xd800 && cut <= 0xdbff ? failureMaxLength - 1 : failureMaxLength,
  );
}
