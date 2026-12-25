import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  FlagRuleComparison,
  PeopleFilterKind,
  type FlagRuleSummary,
  type PeopleFilter,
} from "@nocturne/api-client";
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
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  const settled = { refresh: async () => {} };
  const resource = (rules: () => unknown[], teamId?: string) => {
    const failed = () => state.failed || (!!teamId && state.failedTeams.includes(teamId));
    return remoteQuery(
      () => (failed() || state.pending ? undefined : { rules: rules(), limit: 20 }),
      {
        error: () => (failed() ? new Error("down") : undefined),
        ...settled,
      }
    );
  };
  return {
    getFlagRules: () => resource(() => state.personal),
    getTeamFlagRules: (teamId: string) => {
      state.teamReads.push(teamId);
      return resource(() => state.ofTeams[teamId] ?? [], teamId);
    },
    getFlagRuleFacts: () =>
      remoteQuery(() => ({ presets: fixtures.FLAG_PRESETS, facts: fixtures.FLAG_FACTS }), settled),
  };
});

import PeopleRuleStrip from "./PeopleRuleStrip.svelte";

const ward = { id: "0193b6a0-0000-7000-8000-0000000000b1", name: "Ward 4" };
const clinic = { id: "0193b6a0-0000-7000-8000-0000000000b2", name: "Clinic" };

const BELOW: PeopleFilter = {
  kind: PeopleFilterKind.Fact,
  dataset: "glucose_statistics",
  field: "timeBelow",
  days: 14,
  comparison: FlagRuleComparison.Above,
  value: 4,
};
const FLAGGED: PeopleFilter = { kind: PeopleFilterKind.Flagged };

function summary(
  overrides: Parameters<typeof makeRule>[0] = {},
  cannotCheckCount = 0
): FlagRuleSummary {
  return { rule: makeRule(overrides), cannotCheckCount };
}

const chips = () => page.getByTestId("people-rule-chip");

function chipTexts(): string[] {
  return chips()
    .elements()
    .map((chip) => chip.textContent?.replace(/\s+/g, " ").trim() ?? "");
}

/** What a screen reader reads after a chip's name: the text its `aria-describedby` names. */
function descriptionOf(chip: Element): string[] {
  const described = document.getElementById(chip.getAttribute("aria-describedby") ?? "");
  return [...(described?.children ?? [])].map((line) => line.textContent?.trim() ?? "");
}

/** Opens the chips, which a test's page, with no container to measure, folds behind their count. */
async function unfold() {
  await page.getByRole("button", { name: /^\d+ flag rules?$/ }).click();
}

async function show(teams: (typeof ward)[], filters: PeopleFilter[] = []) {
  const onFilter = vi.fn<(filters: PeopleFilter[]) => void>();
  await render(PeopleRuleStrip, { props: { teams, filters, onFilter } });
  return onFilter;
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

  it("states the rules on one line with no heading, the viewer's own marked Yours, a shared rule once", async () => {
    state.ofTeams[ward.id] = [
      summary(),
      summary({ field: "mean", comparison: FlagRuleComparison.Above, value: 180 }),
    ];
    state.personal = [
      summary(),
      summary({ dataset: "current_status", field: "hoursSinceReading", days: undefined, value: 2 }),
    ];
    await show([ward]);

    await expect.element(page.getByTestId("people-rule-strip")).toBeInTheDocument();
    expect(state.teamReads).toEqual([ward.id]);
    expect(chipTexts()).toEqual([
      "Below range > 4% · 14 days",
      "Mean glucose > 180 mg/dL · 14 days",
      "Hours since the last reading > 2 h Yours",
    ]);
    expect(page.getByRole("heading").elements()).toHaveLength(0);
    expect(
      page
        .getByText("Ward 4")
        .elements()
        .filter((element) => !element.closest(".sr-only"))
    ).toHaveLength(0);
    expect(page.getByTestId("people-rule-strip").element().getAttribute("aria-label")).toBe(
      "Flag rules"
    );
  });

  it("states a rule's sentence and owner in a tooltip on hover and on focus, and never in a title", async () => {
    state.ofTeams[ward.id] = [summary()];
    state.personal = [summary({ field: "mean", value: 200 })];
    await show([ward]);
    await unfold();
    await expect.element(chips().first()).toBeVisible();
    for (const chip of chips().elements()) expect(chip.hasAttribute("title")).toBe(false);

    await chips().first().hover();
    const tooltip = page.getByTestId("people-rule-tooltip");
    await expect.element(tooltip).toBeVisible();
    await expect
      .element(tooltip)
      .toMatchTextContent("Time below consensus range in the last 14 days is above 4%");
    await expect.element(tooltip).toMatchTextContent("Team: Ward 4");
    await expect
      .element(tooltip)
      .toMatchTextContent("Shows all the people in this list that match this condition.");
    expect(
      page.getByRole("list", { name: "Filter the list by the condition of a flag rule" }).elements()
    ).toHaveLength(1);
    await userEvent.unhover(chips().first());
    await userEvent.keyboard("{Escape}");
    await expect.poll(() => tooltip.elements()).toHaveLength(0);

    chips().nth(1).element().focus();
    await userEvent.keyboard("{Shift>}{Tab}{/Shift}{Tab}");
    await expect.element(tooltip).toBeVisible();
    await expect
      .element(tooltip)
      .toMatchTextContent("Mean glucose in the last 14 days is above 200 mg/dL");
    await expect.element(tooltip).toMatchTextContent("Your rule");
    expect(tooltip.element().textContent).not.toContain("Shows all the people");
  });

  it("keeps the people a rule cannot be checked for out of the chip, in the tooltip and the description", async () => {
    state.ofTeams[ward.id] = [summary({}, 2)];
    state.personal = [
      summary({ field: "mean", value: 200 }, 3),
      summary({ field: "mean", value: 250 }),
    ];
    await show([ward]);

    await unfold();
    await expect.element(chips().first()).toBeVisible();
    expect(chipTexts().join(" ")).not.toMatch(/not checked|Cannot/);
    const [team, own, checked] = chips().elements();
    expect(descriptionOf(team)).toEqual([
      "Time below consensus range in the last 14 days is above 4%",
      "Team: Ward 4",
      "Shows all the people in this list that match this condition.",
      "Cannot be checked for 2 of the people this team follows that you can see.",
    ]);
    expect(descriptionOf(own)).toEqual([
      "Mean glucose in the last 14 days is above 200 mg/dL",
      "Your rule",
      "Cannot be checked for 3 of the people you follow.",
    ]);
    expect(descriptionOf(checked)).toEqual([
      "Mean glucose in the last 14 days is above 250 mg/dL",
      "Your rule",
    ]);

    await chips().first().hover();
    await expect
      .element(page.getByTestId("people-rule-tooltip"))
      .toMatchTextContent(
        "Cannot be checked for 2 of the people this team follows that you can see."
      );
  });

  it("adds the rule's own condition as a data filter on a press, after the filters the list has", async () => {
    state.ofTeams[ward.id] = [summary()];
    const onFilter = await show([ward], [FLAGGED]);
    await unfold();

    await expect.element(chips().first()).toHaveAttribute("aria-pressed", "false");
    await chips().first().click();

    expect(onFilter).toHaveBeenCalledExactlyOnceWith([FLAGGED, BELOW]);
  });

  it("shows a chip as pressed when an equal data filter is active, and removes that filter on a press", async () => {
    state.ofTeams[ward.id] = [summary(), summary({ field: "mean", value: 180 })];
    const onFilter = await show([ward], [FLAGGED, { ...BELOW }]);
    await unfold();

    await expect.element(chips().first()).toHaveAttribute("aria-pressed", "true");
    await expect.element(chips().nth(1)).toHaveAttribute("aria-pressed", "false");
    expect(chips().first().element().querySelector("svg")).not.toBeNull();
    expect(chips().nth(1).element().querySelector("svg")).toBeNull();
    await chips().first().click();

    expect(onFilter).toHaveBeenCalledExactlyOnceWith([FLAGGED]);
  });

  it("takes no press at the most filters, and says why, but still removes a pressed rule's filter", async () => {
    state.ofTeams[ward.id] = [summary(), summary({ field: "mean", value: 180 })];
    const onFilter = await show([ward], [BELOW, ...Array<PeopleFilter>(9).fill(FLAGGED)]);
    await unfold();

    const [pressed, blocked] = chips().elements();
    await expect.element(chips().nth(1)).toHaveAttribute("aria-disabled", "true");
    expect(descriptionOf(blocked).at(-1)).toBe(
      "You have 10 filters, the maximum. Remove a filter to add this filter."
    );
    expect(pressed.hasAttribute("aria-disabled")).toBe(false);
    await chips().nth(1).click({ force: true });
    expect(onFilter).not.toHaveBeenCalled();

    await chips().first().click();
    expect(onFilter).toHaveBeenCalledExactlyOnceWith(Array<PeopleFilter>(9).fill(FLAGGED));
  });

  it("links to the viewer's rules from an icon with a name, as a change where they may change them", async () => {
    await show([]);

    const link = page.getByRole("link", { name: "Edit flag rules" });
    await expect.element(link).toBeVisible();
    expect(link.element().getAttribute("href")).toBe("/people/rules");
  });

  it("links to the viewer's rules to see them in the demo, which refuses a change", async () => {
    pageState.data.refusedAsDemoSubject = true;
    pageState.data.refusedStaffWritesAsDemoSubject = true;
    await show([]);

    await expect.element(page.getByRole("link", { name: "See flag rules" })).toBeVisible();
  });

  it("says when no rule applies", async () => {
    await show([]);

    await expect
      .element(page.getByTestId("people-rule-strip-empty"))
      .toMatchTextContent("No flag rules.");
  });

  it("folds the chips behind a count on a narrow screen, and opens them on a press", async () => {
    state.personal = [summary(), summary({ field: "mean", value: 200 })];
    await show([]);

    const toggle = page.getByRole("button", { name: "2 flag rules" });
    await expect.element(toggle).toHaveAttribute("aria-expanded", "false");
    expect(page.getByTestId("people-rule-chips").element().className).toMatch(/(^|\s)hidden(\s|$)/);

    await toggle.click();

    await expect.element(toggle).toHaveAttribute("aria-expanded", "true");
    expect(page.getByTestId("people-rule-chips").element().className).toMatch(/(^|\s)flex(\s|$)/);
  });

  it("holds its line while the rules load, so the list below does not move", async () => {
    state.pending = true;
    const { container } = await render(PeopleRuleStrip, {
      props: { teams: [], filters: [], onFilter: () => {} },
    });

    await expect.poll(() => container.querySelector('div.h-8[aria-hidden="true"]')).not.toBeNull();
    expect(page.getByTestId("people-rule-strip").elements()).toHaveLength(0);
  });

  it("states the same rule of two teams once, and names both teams and what each cannot check", async () => {
    state.ofTeams[ward.id] = [summary({}, 1)];
    state.ofTeams[clinic.id] = [summary()];
    state.personal = [summary()];
    await show([ward, clinic]);

    await expect.element(page.getByTestId("people-rule-strip")).toBeInTheDocument();
    expect(chipTexts()).toEqual(["Below range > 4% · 14 days"]);
    expect(descriptionOf(chips().first().element())).toEqual([
      "Time below consensus range in the last 14 days is above 4%",
      "Teams: Ward 4 and Clinic",
      "Shows all the people in this list that match this condition.",
      "Ward 4: Cannot be checked for 1 of the people this team follows that you can see.",
    ]);
  });

  it("states the other rules when one team's rules did not load, and names that team", async () => {
    state.failedTeams = [clinic.id];
    state.ofTeams[ward.id] = [summary()];
    state.personal = [summary({ field: "mean", value: 200 })];
    await show([ward, clinic]);

    await expect
      .element(page.getByTestId("people-rule-group-failed"))
      .toMatchTextContent("The rules of Clinic did not load.");
    expect(chipTexts()).toEqual([
      "Below range > 4% · 14 days",
      "Mean glucose > 200 mg/dL · 14 days Yours",
    ]);
    expect(page.getByText("The flag rules did not load.").elements()).toHaveLength(0);
  });

  it("names the team whose rules did not load when no other rule applies", async () => {
    state.failedTeams = [clinic.id];
    await show([clinic]);

    await expect.element(page.getByTestId("people-rule-group-failed")).toBeVisible();
    expect(chips().elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: /flag rule/ }).elements()).toHaveLength(0);
  });

  it("says the rules did not load and still links to them", async () => {
    state.failed = true;
    await show([ward]);

    await expect.element(page.getByText("The flag rules did not load.")).toBeVisible();
    await expect.element(page.getByRole("link", { name: "See flag rules" })).toBeVisible();
  });
});
