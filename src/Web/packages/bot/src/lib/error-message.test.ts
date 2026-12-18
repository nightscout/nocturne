import { describe, expect, it } from "vitest";
import { MarkFailedRequestSchema } from "@nocturne/api-client/schemas";
import { fitFailureError } from "./error-message.js";

const max = MarkFailedRequestSchema.shape.error.unwrap().maxLength as number;

describe("fitFailureError", () => {
  it("leaves a message within the backend's limit as it is", () => {
    expect(fitFailureError("x".repeat(max))).toBe("x".repeat(max));
  });

  it("cuts a longer message to the backend's limit, which the request schema then accepts", () => {
    const fitted = fitFailureError("x".repeat(max + 500));
    expect(fitted).toHaveLength(max);
    expect(MarkFailedRequestSchema.safeParse({ error: fitted }).success).toBe(
      true,
    );
  });

  it("does not leave half a surrogate pair at the cut", () => {
    const fitted = fitFailureError("x".repeat(max - 1) + "\u{1F600}" + "y");
    expect(fitted).toBe("x".repeat(max - 1));
  });
});
