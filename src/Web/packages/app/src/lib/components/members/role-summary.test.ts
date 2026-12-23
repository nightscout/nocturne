import { describe, expect, it } from "vitest";
import { RoleAccessLevel, type TenantRoleDto } from "@nocturne/api-client";
import { roleSummary } from "./role-summary.svelte.js";

const follower: TenantRoleDto = {
  slug: "follower",
  isSystem: true,
  accessLevel: RoleAccessLevel.ReadOnly,
  permissions: ["glucose.read", "treatments.read", "devices.read", "alerts.read", "device.notify"],
};

describe("roleSummary", () => {
  it("says what the built-in Follower role sees, and that it changes nothing", () => {
    expect(roleSummary(follower)).toMatch(/alert rules, but cannot change them/);
  });

  it.each<[string, Partial<TenantRoleDto>]>([
    ["is another role", { slug: "viewer" }],
    ["was made by an owner", { isSystem: false }],
    ["can change something", { accessLevel: RoleAccessLevel.ReadAndLogTreatments }],
    ["lost the alert rules", { permissions: ["glucose.read", "treatments.read", "devices.read"] }],
  ])("says nothing of a role that %s", (_, edit) => {
    expect(roleSummary({ ...follower, ...edit })).toBeUndefined();
  });
});
