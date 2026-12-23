import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";

const state = vi.hoisted(() => ({
  teams: [] as { id: string; name: string; kind: string }[],
  teamReads: 0,
}));

vi.mock("#lib/api/generated/flagRules.generated.remote.js", async () => {
  const fixtures = await import("#lib/components/people/flag-rule-fixtures.js");
  const read = () => remoteQuery(() => ({ rules: [], limit: 20 }), { refresh: async () => {} });
  return {
    getFlagRules: read,
    getFlagRuleFacts: () =>
      remoteQuery(() => ({ presets: fixtures.FLAG_PRESETS, facts: fixtures.FLAG_FACTS }), {
        refresh: async () => {},
      }),
    createFlagRule: async () => ({}),
    updateFlagRule: async () => ({}),
    deleteFlagRule: async () => {},
    getTeamFlagRules: read,
    createTeamFlagRule: async () => ({}),
    updateTeamFlagRule: async () => ({}),
    deleteTeamFlagRule: async () => {},
    previewFlagRule: () =>
      remoteQuery(() => ({ flagged: 0, checked: 0, pending: 0, cannotCheck: 0 }), {
        refresh: async () => {},
      }),
  };
});

vi.mock("#lib/api/generated/teams.generated.remote.js", () => ({
  getMyTeams: () => {
    state.teamReads++;
    return remoteQuery(() => ({ items: state.teams, canCreate: false }), {
      refresh: async () => {},
    });
  },
}));

import RulesPage from "./+page.svelte";

const ward = { id: "0193b6a0-0000-7000-8000-0000000000e1", name: "Ward 4", kind: "manager" };
const clinic = { id: "0193b6a0-0000-7000-8000-0000000000e2", name: "Demo clinic", kind: "staff" };

describe("the flag rules page", () => {
  beforeEach(() => {
    pageState.data = {};
    state.teams = [];
    state.teamReads = 0;
  });

  it("lets the viewer add a rule of their own", async () => {
    await render(RulesPage);

    const own = page.getByTestId("flag-rules-own");
    await expect.element(own.getByRole("button", { name: "Add a rule" })).toBeEnabled();
    expect(page.getByTestId("flag-rules-demo").elements()).toHaveLength(0);
  });

  it("shows each team's rules first, with controls only for a team the viewer manages", async () => {
    state.teams = [ward, { ...clinic, name: "Ward 5" }];
    await render(RulesPage);

    const teams = page.getByTestId("flag-rules-team");
    await expect.element(teams.first()).toMatchTextContent("Ward 4");
    await expect.element(teams.first().getByRole("button", { name: "Add a rule" })).toBeEnabled();
    await expect
      .element(teams.nth(1))
      .toMatchTextContent("Only a manager of the team can change them.");
    expect(teams.nth(1).getByRole("button", { name: "Add a rule" }).elements()).toHaveLength(0);
  });

  it("offers the clinic persona no rule to change, and says why", async () => {
    state.teams = [clinic];
    pageState.data = {
      refusedAsDemoSubject: true,
      refusedStaffWritesAsDemoSubject: false,
      demoPersona: "clinic",
    };
    await render(RulesPage);

    await expect
      .element(page.getByTestId("flag-rules-demo"))
      .toMatchTextContent("You cannot change flag rules in the demo.");
    await expect.element(page.getByTestId("flag-rules-team")).toMatchTextContent("Demo clinic");
    expect(page.getByRole("button", { name: "Add a rule" }).elements()).toHaveLength(0);
  });

  it("does not read teams for the personal persona, and offers no rule to change", async () => {
    pageState.data = {
      refusedAsDemoSubject: true,
      refusedStaffWritesAsDemoSubject: true,
      demoPersona: null,
    };
    await render(RulesPage);

    await expect.element(page.getByTestId("flag-rules-demo")).toBeVisible();
    expect(state.teamReads).toBe(0);
    expect(page.getByRole("button", { name: "Add a rule" }).elements()).toHaveLength(0);
  });
});
