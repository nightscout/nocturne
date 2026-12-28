import { describe, expect, it } from "vitest";
import { ruleRefusalCodes } from "./ruleRefusal.svelte";
import { describeSubmitError } from "#lib/forms/submit-error.js";

const refused = (scopes?: string[]) => ({
  status: 403,
  body: { message: "English detail", code: "rule_data_unreadable", scopes },
});

const described = (scopes?: string[]) => {
  const err = refused(scopes);
  return describeSubmitError(err, "Could not save.", ruleRefusalCodes(err));
};

describe("ruleRefusalCodes", () => {
  it("names the missing permission by its label", () => {
    expect(described(["devices.read"])).toBe(
      "This alert uses data that your access does not include. To save it, you need the permission “View device status”."
    );
  });

  it.each([[["*"]], [["unknown.read"]], [undefined]])("names no permission for %j", (scopes) => {
    expect(described(scopes)).toBe("This alert uses data that your access does not include.");
  });
});
