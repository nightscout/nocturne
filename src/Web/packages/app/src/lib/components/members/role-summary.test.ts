import { describe, expect, it } from "vitest";
import { RoleAccessLevel, type TenantRoleDto } from "@nocturne/api-client";
import { followerRole } from "#lib/test-stubs/follower-role.js";
import { roleSummary } from "./role-summary.svelte.js";

const without = (permission: string) => followerRole.permissions?.filter((p) => p !== permission);

describe("roleSummary", () => {
  it("says what the built-in Follower role sees, and that it changes nothing", () => {
    const words = roleSummary(followerRole);
    expect(words?.lead).toMatch(/can see all of these items, but cannot change them/);
    expect(words?.alerts).toBe("If they acknowledge an alert, it stops for them only.");
  });

  it.each([
    ["the alert rules", /alert rules/],
    ["the therapy settings", /basal rates, carb ratios, and targets/],
    [
      "every part of the patient record",
      /name, picture, pronouns, sex, date of birth, type of diabetes, date of diagnosis, and time zone/,
    ],
    ["body weight and travel", /Body weight.*travel/],
    ["the settings AAPS shares", /AAPS shares with paired phones.*pairing keys/],
    ["the last remote commands", /last remote command of each type.*answer.*size of a bolus/],
    ["the remote commands a phone accepts", /remote commands.*accepts.*limits/],
  ])("names %s that the role opens", (_, words) => {
    expect(roleSummary(followerRole)?.sees.some((item) => words.test(item))).toBe(true);
  });

  it("leaves no permission unsaid that an edit gave the role", () => {
    expect(roleSummary(followerRole)?.others).toEqual([]);
    const permissions = [...(followerRole.permissions ?? []), "sleep.read", "goals.write"];
    expect(roleSummary({ ...followerRole, permissions })?.others).toEqual([
      "sleep.read",
      "goals.write",
    ]);
  });

  it.each<[string, Partial<TenantRoleDto>]>([
    ["is another role", { slug: "viewer" }],
    ["can change something", { accessLevel: RoleAccessLevel.ReadAndLogTreatments }],
    ["lost the alert rules", { permissions: without("alerts.read") }],
    ["lost the therapy settings", { permissions: without("therapy.read") }],
  ])("says nothing of a role that %s", (_, edit) => {
    expect(roleSummary({ ...followerRole, ...edit })).toBeUndefined();
  });
});
