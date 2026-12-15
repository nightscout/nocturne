import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { rateLimitedError } from "#lib/forms/submit-messages.svelte.js";
import { describeError, describeRunError, errorText } from "./app-builds-copy.svelte";

const exceptionSource = readFileSync(
  new URL(
    "../../../../../../../../API/Nocturne.API/Services/AppBuilds/AppBuildException.cs",
    import.meta.url
  ),
  "utf8"
);
const codes = [...exceptionSource.matchAll(/public const string \w+ = "([a-z_]+)";/g)].map(
  (match) => match[1]
);

describe("app build error copy", () => {
  it("reads every code AppBuildException declares", () => {
    expect(codes.length).toBeGreaterThan(20);
  });

  it.each(codes)("has a sentence for %s", (code) => {
    expect(errorText(code)).toEqual(expect.any(String));
    expect(describeError({ status: 400, body: { message: code } })).toBe(errorText(code));
  });

  it("answers the statuses the generated wrappers forward without a code", () => {
    const limited = describeError({
      status: 429,
      body: { message: "Too many requests" },
    });
    expect(limited).not.toMatch(/GitHub/);
    expect(limited).toBe(rateLimitedError());
    expect(describeError({ status: 404, body: { message: "Not found" } })).toMatch(
      /Reload the page/
    );
    expect(describeError(new Error("network"))).toMatch(/Try again/);
  });

  it("answers a 403 without a known code as a permission refusal", () => {
    expect(describeError({ status: 403, body: { message: "Forbidden" } })).toBe(
      errorText("forbidden")
    );
  });

  it.each(["not_linked", "unknown_target", "not_configured", "run_not_found"])(
    "answers a 404 that carries %s with the sentence for that code, on the list and on one build",
    (code) => {
      const refusal = { status: 404, body: { message: "Not found", code } };
      expect(describeError(refusal)).toBe(errorText(code));
      expect(describeRunError(refusal)).toBe(errorText(code));
    }
  );

  it("gives each 404 code its own sentence", () => {
    const sentences = ["not_linked", "unknown_target", "not_configured", "run_not_found"].map(
      errorText
    );
    expect(new Set(sentences).size).toBe(4);
  });

  it("answers a repository GitHub does not have the same way on the list and on one build", () => {
    const refusal = { status: 409, body: { message: "repository_not_found" } };
    expect(describeRunError(refusal)).toBe(errorText("repository_not_found"));
    expect(describeRunError(refusal)).toBe(describeError(refusal));
  });

  it("answers a 404 on one build that carries no known code without naming what is missing", () => {
    for (const body of [{ message: "Not found" }, { message: "Not found", code: "other_code" }]) {
      const sentence = describeRunError({ status: 404, body });
      expect(sentence).toBe("Nocturne could not get the details of this build. Reload the page.");
      expect(sentence).not.toBe(errorText("run_not_found"));
    }
    expect(describeRunError({ status: 502, body: { message: "github_unavailable" } })).toBe(
      errorText("github_unavailable")
    );
  });

  it("does not answer an unknown code with its text", () => {
    expect(errorText("constructor")).toBeUndefined();
    expect(describeError({ status: 400, body: { message: "a server sentence" } })).not.toContain(
      "a server sentence"
    );
  });
});
