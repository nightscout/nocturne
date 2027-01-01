import { describe, expect, it } from "vitest";
import { canListRoles } from "./roles.js";

describe("canListRoles", () => {
  it.each(["roles.manage", "members.invite", "members.manage", "*"])("is true with %s", (scope) => {
    expect(canListRoles(["glucose.read", scope])).toBe(true);
  });

  it("is false without one of them", () => {
    expect(canListRoles(["glucose.read", "sharing.manage", "reports.read"])).toBe(false);
    expect(canListRoles([])).toBe(false);
  });
});
