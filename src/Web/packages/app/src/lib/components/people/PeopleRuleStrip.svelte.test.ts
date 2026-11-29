import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { FlagRuleComparison, type FlagRuleSummary } from "@nocturne/api-client";
import { page as pageState } from "$app/state";
import { makeRule } from "./flag-rule-fixtures.js";

const state = vi.hoisted(() => ({
  personal: [] as unknown[],
  ofTeams: {} as Record<string, unknown[]>,
  failed: false,
  pending: false,
  failedTeams: [] as string[],
  teamReads: [] as string[],
}));

vi.mock("#lib/api/generated/flagRules.generated.remote.js", async () => {
  const fixtures = await import("./flag-rule-fixtures.js");
  const resource = (rules: () => unknown[], teamId?: string) => ({
    get current() {
      const failed = state.failed || (!!teamId && state.failedTeams.includes(teamId));
      return failed || state.pending ? undefined : { rules: rules(), limit: 20 };
    },
    get error() {
      return state.failed || (!!teamId && state.failedTeams.includes(teamId)) ? new Error("down") : undefined;
    },
    refresh: async () => {},
  });
  return {
    getFlagRules: () => resource(() => state.personal),
    getTeamFlagRules: (teamId: string) => {
      state.teamReads.push(teamId);
      return resource(() => state.ofTeams[teamId] ?? [], teamId);
    },
    getFlagRuleFacts: () => ({
      current: { presets: fixtures.FLAG_PRESETS, facts: fixtures.FLAG_FACTS },
      error: undefined,
      refresh: async () => {},
    }),
  };
});

import PeopleRuleStrip from "./PeopleRuleStrip.svelte";

const ward = { id: "0193b6a0-0000-7000-8000-0000000000b1", name: "Ward 4" };
const clinic = { id: "0193b6a0-0000-7000-8000-0000000000b2", name: "Clinic" };

function groupLabels(): string[] {
  return page
    .getByTestId("people-rule-group")
    .elements()
    .map((group) => group.querySelector("span")?.textContent?.trim() ?? "");
}

function summary(overrides: Parameters<typeof makeRule>[0] = {}, cannotCheckCount = 0): FlagRuleSummary {
  return { rule: makeRule(overrides), cannotCheckCount };
}

function chipTexts(): string[] {
  return page
    .getByTestId("people-rule-chip")
    .elements()
    .map((chip) => chip.textContent?.replace(/\s+/g, " ").trim() ?? "");
}

describe("PeopleRuleStrip", () => {
  beforeEach(() => {
    for (const key of Object.keys(pageState.data)) delete pageState.data[key];
    state.personal = [];
    state.ofTeams = {};
    state.failed = false;
    state.pending = false;
    state.failedTeams = [];
    state.teamReads = [];
  });

  it("states each team's rules under its name and the viewer's own under Yours, a shared rule once", async () => {
    state.ofTeams[ward.id] = [summary(), summary({ field: "mean", comparison: FlagRuleComparison.Above, value: 180 })];
    state.personal = [summary(), summary({ dataset: "current_status", field: "hoursSinceReading", days: undefined, value: 2 })];
    render(PeopleRuleStrip, { props: { teams: [ward] } });

    await expect.element(page.getByTestId("people-rule-strip")).toBeInTheDocument();
    expect(state.teamReads).toEqual([ward.id]);
    expect(chipTexts()).toEqual([
      "Below 70 > 4% · 14 days",
      "Mean glucose > 180 mg/dL · 14 days",
      "Hours since the last reading > 2 h",
    ]);
    expect(groupLabels()).toEqual(["Ward 4", "Yours"]);
    const chip = page.getByTestId("people-rule-chip").first().element();
    expect(chip.getAttribute("title")).toBe("Time below consensus range in the last 14 days is above 4%\nTeam: Ward 4");
  });

  it("links to the viewer's rules, as a change where they may change them", async () => {
    render(PeopleRuleStrip, { props: { teams: [] } });

    const link = page.getByRole("link", { name: "Edit your rules" });
    await expect.element(link).toBeVisible();
    expect(link.element().getAttribute("href")).toBe("/people/rules");
  });

  it("links to the viewer's rules to see them in the demo, which refuses a change", async () => {
    pageState.data.refusedAsDemoSubject = true;
    pageState.data.refusedStaffWritesAsDemoSubject = true;
    render(PeopleRuleStrip, { props: { teams: [] } });

    await expect.element(page.getByRole("link", { name: "See your rules" })).toBeVisible();
  });

  it("says when no rule applies", async () => {
    render(PeopleRuleStrip, { props: { teams: [] } });

    await expect.element(page.getByTestId("people-rule-strip-empty")).toHaveTextContent("No flag rules.");
  });

  it("states the people a rule cannot be checked for, to a screen reader and in the tooltip", async () => {
    state.ofTeams[ward.id] = [summary({}, 2)];
    state.personal = [summary({ field: "mean", value: 200 }, 3)];
    render(PeopleRuleStrip, { props: { teams: [ward] } });

    await expect.element(page.getByTestId("people-rule-strip")).toBeInTheDocument();
    const [team, own] = page.getByTestId("people-rule-chip").elements();
    expect(team.textContent?.replace(/\s+/g, " ")).toContain("· 2 not checked");
    expect(team.querySelector(".sr-only")?.textContent).toContain(
      "Cannot be checked for 2 of the people this team follows that you can see"
    );
    expect(own.getAttribute("title")).toBe(
      "Mean glucose in the last 14 days is above 200 mg/dL\nYour rule\nCannot be checked for 3 of the people you follow."
    );
  });

  it("folds the chips behind a count on a narrow screen, and opens them on a press", async () => {
    state.personal = [summary(), summary({ field: "mean", value: 200 })];
    render(PeopleRuleStrip, { props: { teams: [] } });

    const toggle = page.getByRole("button", { name: "2 flag rules" });
    await expect.element(toggle).toHaveAttribute("aria-expanded", "false");
    expect(page.getByTestId("people-rule-chips").element().className).toMatch(/(^|\s)hidden(\s|$)/);

    await toggle.click();

    await expect.element(toggle).toHaveAttribute("aria-expanded", "true");
    expect(page.getByTestId("people-rule-chips").element().className).toMatch(/(^|\s)flex(\s|$)/);
  });

  it("holds its line while the rules load, so the list below does not move", async () => {
    state.pending = true;
    const { container } = render(PeopleRuleStrip, { props: { teams: [] } });

    await expect.poll(() => container.querySelector('div.h-8[aria-hidden="true"]')).not.toBeNull();
    expect(page.getByTestId("people-rule-strip").elements()).toHaveLength(0);
  });

  it("states the same rule of two teams under each team's name", async () => {
    state.ofTeams[ward.id] = [summary()];
    state.ofTeams[clinic.id] = [summary()];
    render(PeopleRuleStrip, { props: { teams: [ward, clinic] } });

    await expect.element(page.getByTestId("people-rule-strip")).toBeInTheDocument();
    expect(groupLabels()).toEqual(["Ward 4", "Clinic"]);
    expect(chipTexts()).toEqual(["Below 70 > 4% · 14 days", "Below 70 > 4% · 14 days"]);
  });

  it("states the other rules when one team's rules did not load, and names that team", async () => {
    state.failedTeams = [clinic.id];
    state.ofTeams[ward.id] = [summary()];
    state.personal = [summary({ field: "mean", value: 200 })];
    render(PeopleRuleStrip, { props: { teams: [ward, clinic] } });

    await expect.element(page.getByTestId("people-rule-group-failed")).toHaveTextContent("The rules of Clinic did not load.");
    expect(groupLabels()).toEqual(["Ward 4", "Yours"]);
    expect(page.getByText("The flag rules did not load.").elements()).toHaveLength(0);
  });

  it("says the rules did not load and still links to them", async () => {
    state.failed = true;
    render(PeopleRuleStrip, { props: { teams: [ward] } });

    await expect.element(page.getByText("The flag rules did not load.")).toBeVisible();
    await expect.element(page.getByRole("link", { name: "See your rules" })).toBeVisible();
  });
});
