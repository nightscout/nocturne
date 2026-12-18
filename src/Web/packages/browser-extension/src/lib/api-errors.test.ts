import { ApiException } from "@nocturne/api-client";
import { describe, expect, it } from "vitest";
import { serverError } from "./api-errors";

describe("serverError", () => {
  it("reads a typed body the generated client throws as a plain object", () => {
    const thrown = { error: "authorization_pending", error_description: "Not approved yet." };
    expect(serverError(thrown)).toEqual({ status: null, body: thrown });
  });

  it("takes the status from a thrown ProblemDetails", () => {
    expect(serverError({ title: "Forbidden", status: 403 })?.status).toBe(403);
  });

  it("parses the response text of an untyped ApiException", () => {
    const thrown = new ApiException("x", 500, '{"title":"Broken"}', {}, null);
    expect(serverError(thrown)).toEqual({ status: 500, body: { title: "Broken" } });
  });

  it("is null for a network failure", () => {
    expect(serverError(new TypeError("Failed to fetch"))).toBeNull();
  });
});
