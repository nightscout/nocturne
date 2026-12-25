import { describe, expect, it } from "vitest";
import { RoleAccessLevel, type TenantRoleDto } from "@nocturne/api-client";
import { roleSummary } from "./role-summary.svelte.js";

const follower: TenantRoleDto = {
  slug: "follower",
  isSystem: true,
  accessLevel: RoleAccessLevel.ReadOnly,
  permissions: [
    "glucose.read",
    "treatments.read",
    "devices.read",
    "therapy.read",
    "alerts.read",
    "device.notify",
  ],
};

const without = (permission: string) => follower.permissions?.filter((p) => p !== permission);

describe("roleSummary", () => {
  it("says what the built-in Follower role sees, and that it changes nothing", () => {
    expect(roleSummary(follower)).toMatch(
      /alert rules.*therapy settings.*patient record.*Cannot change any of this/
    );
  });

  it("names the push token and the settings document that therapy.read opens", () => {
    expect(roleSummary(follower)).toMatch(
      /push token of the phone.*settings document.*pairing keys/
    );
  });

  it.each<[string, Partial<TenantRoleDto>]>([
    ["is another role", { slug: "viewer" }],
    ["was made by an owner", { isSystem: false }],
    ["can change something", { accessLevel: RoleAccessLevel.ReadAndLogTreatments }],
    ["lost the alert rules", { permissions: without("alerts.read") }],
    ["lost the therapy settings", { permissions: without("therapy.read") }],
  ])("says nothing of a role that %s", (_, edit) => {
    expect(roleSummary({ ...follower, ...edit })).toBeUndefined();
  });
});
