import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  FlagRuleComparison,
  NotificationUrgency,
  type FlagRuleSummary,
} from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { FLAG_FACTS, FLAG_PRESETS, makeRule } from "./flag-rule-fixtures.js";

const state = vi.hoisted(() => ({
  rules: [] as unknown[],
  limit: 20,
  create: vi.fn(async (_request: unknown) => ({})),
  update: vi.fn(async (_args: unknown) => ({})),
  remove: vi.fn(async (_ruleId: unknown) => {}),
  teamReads: [] as string[],
  createTeam: vi.fn(async (_args: unknown) => ({})),
  updateTeam: vi.fn(async (_args: unknown) => ({})),
  removeTeam: vi.fn(async (_args: unknown) => {}),
  preview: { flagged: 9, checked: 11, pending: 0, cannotCheck: 0 },
  previews: [] as unknown[],
}));

vi.mock("#lib/api/generated/flagRules.generated.remote.js", async () => {
  const fixtures = await import("./flag-rule-fixtures.js");
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  const settled = { refresh: async () => {} };
  return {
    getFlagRules: () => remoteQuery(() => ({ rules: state.rules, limit: state.limit }), settled),
    getFlagRuleFacts: () =>
      remoteQuery(() => ({ presets: fixtures.FLAG_PRESETS, facts: fixtures.FLAG_FACTS }), settled),
    createFlagRule: state.create,
    updateFlagRule: state.update,
    deleteFlagRule: state.remove,
    getTeamFlagRules: (teamId: string) => {
      state.teamReads.push(teamId);
      return remoteQuery(() => ({ rules: state.rules, limit: state.limit }), settled);
    },
    createTeamFlagRule: state.createTeam,
    updateTeamFlagRule: state.updateTeam,
    deleteTeamFlagRule: state.removeTeam,
    previewFlagRule: (args: unknown) => {
      state.previews.push(args);
      return remoteQuery(() => state.preview, settled);
    },
  };
});

import FlagRulesEditor from "./FlagRulesEditor.svelte";

const personal = { owner: { kind: "personal" as const }, canEdit: true };
const teamId = "0193b6a0-0000-7000-8000-0000000000b1";
const managing = { owner: { kind: "team" as const, teamId }, canEdit: true };
const staffing = { owner: { kind: "team" as const, teamId }, canEdit: false };

function summary(
  cannotCheckCount: number,
  overrides: Parameters<typeof makeRule>[0] = {}
): FlagRuleSummary {
  return { rule: makeRule(overrides), cannotCheckCount };
}

describe("FlagRulesEditor", () => {
  beforeEach(() => {
    state.rules = [];
    state.limit = 20;
    state.create.mockClear();
    state.update.mockClear();
    state.remove.mockClear();
    state.teamReads = [];
    state.createTeam.mockClear();
    state.updateTeam.mockClear();
    state.removeTeam.mockClear();
    state.preview = { flagged: 9, checked: 11, pending: 0, cannotCheck: 0 };
    state.previews = [];
    glucoseUnits.current = "mg/dl";
  });

  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it("lists each rule as a sentence, and how many people it cannot be checked for", async () => {
    state.rules = [
      summary(3),
      summary(0, {
        id: "00000000-0000-7000-8000-000000000002",
        dataset: "current_status",
        field: "hoursSinceReading",
        days: undefined,
        value: 2,
      }),
    ];
    await render(FlagRulesEditor, { props: personal });

    const sentences = page.getByTestId("flag-rule-sentence");
    await expect
      .element(sentences.first())
      .toMatchTextContent("Time below consensus range in the last 14 days is above 4%");
    await expect
      .element(sentences.nth(1))
      .toMatchTextContent("Hours since the last reading is above 2 h");
    const cannotCheck = page.getByTestId("flag-rule-cannot-check");
    await expect
      .element(cannotCheck)
      .toMatchTextContent("Cannot be checked for 3 of the people you follow");
    expect(cannotCheck.elements()).toHaveLength(1);
  });

  it("says a count of people the rules cannot be checked for once when it is the same for each rule", async () => {
    state.rules = [
      summary(3),
      summary(3, { id: "00000000-0000-7000-8000-000000000002", value: 5 }),
    ];
    await render(FlagRulesEditor, { props: personal });

    await expect
      .element(page.getByTestId("flag-rules-cannot-check"))
      .toMatchTextContent("Cannot be checked for 3 of the people you follow.");
    expect(page.getByTestId("flag-rule-cannot-check").elements()).toHaveLength(0);
  });

  it("gives each rule its level as a word and says it is the viewer's", async () => {
    state.rules = [
      summary(0, { level: NotificationUrgency.Info }),
      summary(0, { id: "00000000-0000-7000-8000-000000000002", level: NotificationUrgency.Warn }),
    ];
    await render(FlagRulesEditor, { props: personal });

    const meta = page.getByTestId("flag-rule-meta");
    await expect.element(meta.first()).toMatchTextContent("Information · Your rule");
    await expect.element(meta.nth(1)).toMatchTextContent("Warning · Your rule");
  });

  it("counts the people a draft flags once it stops changing", async () => {
    await render(FlagRulesEditor, { props: personal });
    await page.getByRole("button", { name: "Add a rule" }).click();
    expect(page.getByText("This rule flags", { exact: false }).elements()).toHaveLength(0);

    await page.getByTestId("flag-rule-preset").first().click();

    await expect
      .element(page.getByTestId("flag-rule-preview"))
      .toMatchTextContent("This rule flags 9 of 11 people.");
    expect(state.previews.at(-1)).toEqual({
      dataset: "glucose_statistics",
      field: "timeBelow",
      days: 14,
      comparison: FlagRuleComparison.Above,
      value: 4,
      teamId: undefined,
    });
  });

  it("says how many people a draft cannot be checked for and whose data is still loading", async () => {
    state.preview = { flagged: 1, checked: 1, pending: 2, cannotCheck: 3 };
    await render(FlagRulesEditor, { props: personal });
    await page.getByRole("button", { name: "Add a rule" }).click();
    await page.getByTestId("flag-rule-preset").first().click();

    const preview = page.getByTestId("flag-rule-preview");
    await expect.element(preview).toMatchTextContent("This rule flags 1 of 1 person.");
    await expect.element(preview).toMatchTextContent("The data of 2 more people is loading.");
    await expect
      .element(preview)
      .toMatchTextContent("Cannot be checked for 3 of the people you follow.");
  });

  it("opens on the suggested rules and saves the one picked at warn", async () => {
    await render(FlagRulesEditor, { props: personal });
    await expect.element(page.getByTestId("flag-rules-empty")).toBeVisible();

    await page.getByRole("button", { name: "Add a rule" }).click();
    const presets = page.getByTestId("flag-rule-preset");
    await expect.element(presets.first()).toBeVisible();
    expect(presets.elements()).toHaveLength(FLAG_PRESETS.length);
    await presets.first().click();
    await page.getByRole("button", { name: "Save rule" }).click();

    expect(state.create).toHaveBeenCalledWith({
      dataset: "glucose_statistics",
      field: "timeBelow",
      days: 14,
      comparison: FlagRuleComparison.Above,
      value: 4,
      level: NotificationUrgency.Warn,
    });
  });

  it("shows every fact behind More facts, with its family and its unit", async () => {
    await render(FlagRulesEditor, { props: personal });
    await page.getByRole("button", { name: "Add a rule" }).click();
    await expect.element(page.getByTestId("flag-rule-preset").first()).toBeVisible();
    expect(page.getByTestId("flag-rule-fact-picker").elements()).toHaveLength(0);

    await page.getByRole("button", { name: "More facts" }).click();
    await page.getByTestId("flag-rule-fact-picker").click();

    for (const fact of FLAG_FACTS)
      await expect.element(page.getByRole("option", { name: fact.field.label })).toBeVisible();
    await expect
      .element(page.getByRole("option", { name: "Time below own range" }))
      .toMatchTextContent("Own range");
    await expect
      .element(page.getByRole("option", { name: "Time below consensus range" }))
      .toMatchTextContent("Consensus range");
  });

  it("takes a glucose value in mmol/L and saves it in mg/dL", async () => {
    glucoseUnits.current = "mmol";
    await render(FlagRulesEditor, { props: personal });
    await page.getByRole("button", { name: "Add a rule" }).click();
    await page.getByRole("button", { name: "More facts" }).click();
    await page.getByTestId("flag-rule-fact-picker").click();
    await page.getByRole("option", { name: "Mean glucose" }).click();

    await expect.element(page.getByTestId("flag-rule-unit")).toMatchTextContent("mmol/L");
    await page.getByRole("spinbutton", { name: "Value" }).fill("10");
    await page.getByRole("button", { name: "Save rule" }).click();

    expect(state.create).toHaveBeenCalledTimes(1);
    const request = state.create.mock.calls[0][0] as { field: string; days: number; value: number };
    expect(request.field).toBe("mean");
    expect(request.days).toBe(14);
    expect(request.value).toBeCloseTo(180, 0);
  });

  it("changes a rule in place, its glucose value shown in the viewer's unit", async () => {
    glucoseUnits.current = "mmol";
    const id = "00000000-0000-7000-8000-000000000009";
    state.rules = [summary(0, { id, field: "mean", value: 180 })];
    await render(FlagRulesEditor, { props: personal });

    await page.getByRole("button", { name: "Edit rule" }).click();
    const value = page.getByRole("spinbutton", { name: "Value" });
    await expect.element(value).toBeVisible();
    expect(Number((value.element() as HTMLInputElement).value)).toBeCloseTo(10, 1);
    await value.fill("11");
    await page.getByRole("button", { name: "Save rule" }).click();

    expect(state.update).toHaveBeenCalledTimes(1);
    const args = state.update.mock.calls[0][0] as { ruleId: string; request: { value: number } };
    expect(args.ruleId).toBe(id);
    expect(args.request.value).toBeCloseTo(198, 0);
  });

  it("deletes a rule", async () => {
    const id = "00000000-0000-7000-8000-000000000007";
    state.rules = [summary(0, { id })];
    await render(FlagRulesEditor, { props: personal });

    await page.getByRole("button", { name: "Delete rule" }).click();

    expect(state.remove).toHaveBeenCalledWith(id);
  });

  it("disables adding at the limit and says why", async () => {
    state.limit = 2;
    state.rules = [summary(0), summary(0, { id: "00000000-0000-7000-8000-000000000002" })];
    await render(FlagRulesEditor, { props: personal });

    await expect.element(page.getByRole("button", { name: "Add a rule" })).toBeDisabled();
    await expect
      .element(page.getByTestId("flag-rules-limit"))
      .toMatchTextContent("You have 2 rules, the maximum. Delete a rule to add a new rule.");
  });

  it("allows adding below the limit with no limit sentence", async () => {
    state.rules = [summary(0)];
    await render(FlagRulesEditor, { props: personal });

    await expect.element(page.getByRole("button", { name: "Add a rule" })).toBeEnabled();
    expect(page.getByTestId("flag-rules-limit").elements()).toHaveLength(0);
  });

  describe("a team's rules", () => {
    it("reads, adds, changes and deletes the team's rules for a manager", async () => {
      const id = "00000000-0000-7000-8000-000000000005";
      state.rules = [summary(0, { id })];
      await render(FlagRulesEditor, { props: managing });
      await expect.element(page.getByTestId("flag-rule-sentence")).toBeVisible();

      expect(state.teamReads).toContain(teamId);
      await page.getByRole("button", { name: "Delete rule" }).click();
      expect(state.removeTeam).toHaveBeenCalledWith({ teamId, ruleId: id });

      await page.getByRole("button", { name: "Edit rule" }).click();
      await page.getByRole("spinbutton", { name: "Value" }).fill("5");
      await page.getByRole("button", { name: "Save rule" }).click();
      expect(state.updateTeam).toHaveBeenCalledWith({
        teamId,
        ruleId: id,
        request: expect.objectContaining({ value: 5 }),
      });

      await page.getByRole("button", { name: "Add a rule" }).click();
      await page.getByTestId("flag-rule-preset").first().click();
      await expect
        .element(page.getByTestId("flag-rule-preview-count"))
        .toMatchTextContent("This rule flags 9 of 11 people.");
      expect(state.previews.at(-1)).toEqual(expect.objectContaining({ teamId }));
      await page.getByRole("button", { name: "Save rule" }).click();
      expect(state.createTeam).toHaveBeenCalledWith({
        teamId,
        request: expect.objectContaining({ field: "timeBelow", value: 4 }),
      });
      expect(state.create).not.toHaveBeenCalled();
    });

    it("lists the team's rules for staff with no control to change them", async () => {
      state.rules = [summary(2)];
      await render(FlagRulesEditor, { props: staffing });

      await expect
        .element(page.getByTestId("flag-rule-sentence"))
        .toMatchTextContent("Time below consensus range in the last 14 days is above 4%");
      await expect
        .element(page.getByTestId("flag-rules-cannot-check"))
        .toMatchTextContent(
          "Cannot be checked for 2 of the people this team follows that you can see"
        );
      await expect
        .element(page.getByTestId("flag-rule-meta"))
        .toMatchTextContent("Warning · Team rule");
      expect(page.getByRole("button").elements()).toHaveLength(0);
    });

    it("says the team has no rules", async () => {
      await render(FlagRulesEditor, { props: staffing });

      await expect
        .element(page.getByTestId("flag-rules-empty"))
        .toMatchTextContent("This team has no flag rules.");
    });

    it("states the team's limit when it is reached", async () => {
      state.limit = 2;
      state.rules = [summary(0), summary(0, { id: "00000000-0000-7000-8000-000000000002" })];
      await render(FlagRulesEditor, { props: managing });

      await expect.element(page.getByRole("button", { name: "Add a rule" })).toBeDisabled();
      await expect
        .element(page.getByTestId("flag-rules-limit"))
        .toMatchTextContent("This team has 2 rules, the maximum. Delete a rule to add a new rule.");
    });
  });
});
