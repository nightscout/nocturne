import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  ChartColor,
  FlagFactGlucose,
  GoalAcceptRefusal,
  GoalComparison,
  GoalEventKind,
  GoalFigureData,
  GoalSetRefusal,
  GoalState,
  GoalUncheckableReason,
  type CustomReportRunResponse,
  type GoalFactsResponse,
  type GoalFigure,
  type GoalsResponse,
} from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { overlayFocused } from "#lib/test-utils/overlay-focus.js";
import { formatMediumDate } from "#lib/utils/formatting.js";
import {
  CLINICIAN,
  VIEWER,
  makeFacts,
  makeFigure,
  makeGoal,
  makeGoals,
  makeTrajectoryRun,
} from "./goal-fixtures.js";

const goals = $state<{ data: GoalsResponse | undefined }>({ data: undefined });
const facts = $state<{ data: GoalFactsResponse | undefined }>({ data: undefined });
const figure = $state<{ data: GoalFigure | undefined }>({ data: undefined });
const trajectory = $state<{ data: CustomReportRunResponse | undefined }>({ data: undefined });

const calls = vi.hoisted(() => ({
  create: vi.fn(),
  next: vi.fn(),
  accept: vi.fn(),
  decline: vi.fn(),
  retire: vi.fn(),
  figures: [] as { dataset: string; field: string; days: number }[],
  factReads: 0,
}));

vi.mock("#lib/api/generated/goals.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getGoals: () => remoteQuery(() => goals.data),
    getGoalFacts: () => {
      calls.factReads++;
      return remoteQuery(() => facts.data);
    },
    getGoalFigure: (request: (typeof calls.figures)[number]) => {
      calls.figures.push(request);
      return remoteQuery(() => figure.data);
    },
    createGoal: calls.create,
    proposeNextStep: calls.next,
    acceptGoal: calls.accept,
    declineGoal: calls.decline,
    retireGoal: calls.retire,
  };
});

vi.mock("#lib/api/goal-trajectory.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getGoalTrajectory: () => remoteQuery(() => trajectory.data) };
});

// With reduced motion the old goal's panel, and its buttons, leave at once: these tests are of the writes, and
// GoalsPage.svelte.test.ts has the crossfade.
vi.mock("svelte/motion", async (importOriginal) => ({
  ...(await importOriginal<typeof import("svelte/motion")>()),
  prefersReducedMotion: { current: true },
}));

import GoalsPage from "./GoalsPage.svelte";

const TIR = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const TAR = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";
const CV = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";

/** A proposal for time above range from the clinician, which an owner can accept. */
const proposal = (over: Parameters<typeof makeGoal>[0] = {}) =>
  makeGoal({
    id: TAR,
    field: "timeAbove",
    label: "Time above range",
    color: ChartColor.GlucoseHigh,
    range: { low: 180, variesOverDay: false },
    comparison: GoalComparison.AtMost,
    value: 30,
    state: GoalState.Proposed,
    createdAt: "2026-11-20T09:00:00Z",
    agreedAt: undefined,
    agreedBy: undefined,
    record: [
      {
        kind: GoalEventKind.Proposed,
        subjectId: CLINICIAN,
        name: "Dr. Lena Ortiz",
        at: "2026-11-20T09:00:00Z",
      },
    ],
    steps: [],
    canAccept: true,
    cannotAccept: undefined,
    ...over,
  });

/**
 * A proposal from the clinician for the next step of the time in consensus range goal in force: at
 * least 65%, after 60%.
 */
const nextStep = (over: Parameters<typeof makeGoal>[0] = {}) =>
  makeGoal({
    id: CV,
    value: 65,
    state: GoalState.Proposed,
    previousGoalId: TIR,
    createdAt: "2026-11-20T09:00:00Z",
    agreedAt: undefined,
    agreedBy: undefined,
    record: [
      {
        kind: GoalEventKind.Proposed,
        subjectId: CLINICIAN,
        name: "Dr. Lena Ortiz",
        at: "2026-11-20T09:00:00Z",
      },
    ],
    steps: [
      {
        goalId: TIR,
        comparison: GoalComparison.AtLeast,
        value: 60,
        state: GoalState.Active,
        agreedAt: "2026-11-14T09:00:00Z",
      },
      { goalId: CV, comparison: GoalComparison.AtLeast, value: 65, state: GoalState.Proposed },
    ],
    progress: undefined,
    canAccept: true,
    cannotAccept: undefined,
    ...over,
  });

/** A goal for time above range in force. */
const above = (over: Parameters<typeof makeGoal>[0] = {}) =>
  makeGoal({
    id: TAR,
    field: "timeAbove",
    label: "Time above range",
    color: ChartColor.GlucoseHigh,
    range: { low: 180, variesOverDay: false },
    comparison: GoalComparison.AtMost,
    value: 25,
    steps: [],
    ...over,
  });

const owner = { canSet: true, canPropose: false };
const proposer = { canSet: false, canPropose: true, cannotSet: GoalSetRefusal.NotOwner };

/**
 * A goal command as the page meets it: the goals it refreshes arrive after a round trip, never in
 * the tick of the click, and before the command returns.
 */
const refreshing =
  <T>(refreshed: () => GoalsResponse, result: T) =>
  async () => {
    await new Promise((resolve) => setTimeout(resolve, 20));
    goals.data = refreshed();
    return result;
  };

/** A rejection as a generated command throws it. */
const rejection = (status: number, body: Record<string, unknown>) => ({
  status,
  body: { message: "Request rejected", ...body },
});

const editor = (name: string) => page.getByRole("dialog", { name });
const valueField = () => page.getByRole("spinbutton", { name: "Value" });

async function openEditor(button = "Add goal", title = "Add a goal") {
  const add = page.getByTestId("goal-add");
  await expect.element(add).toMatchTextContent(button);
  await add.click();
  const sheet = editor(title);
  await expect.element(sheet).toBeVisible();
  await Promise.all(
    sheet
      .element()
      .getAnimations()
      .map((animation) => animation.finished)
  );
  return sheet;
}

/** Opens a closed section of the editor's measures, by the kind of data it holds. */
async function openSection(sheet: ReturnType<typeof editor>, name: RegExp) {
  const trigger = sheet.getByRole("button", { name });
  await trigger.click();
  await expect.element(trigger).toHaveAttribute("aria-expanded", "true");
}

/** Picks a measure by its preset once the preset is enabled; one click opens the form. */
async function pickPreset(sheet: ReturnType<typeof editor>, index = 0) {
  const preset = sheet.getByTestId("goal-preset").nth(index);
  await expect.element(preset).toBeEnabled();
  await preset.click();
  await expect.element(page.getByTestId("goal-form")).toBeVisible();
}

beforeEach(async () => {
  await page.viewport(1280, 900);
  pageState.data = {
    user: { subjectId: VIEWER },
    effectivePermissions: ["glucose.read", "reports.read", "goals.write"],
  };
  goals.data = makeGoals([makeGoal({ id: TIR })], owner);
  facts.data = makeFacts();
  figure.data = makeFigure();
  trajectory.data = makeTrajectoryRun();
  glucoseUnits.current = "mg/dl";
  for (const call of [calls.create, calls.next, calls.accept, calls.decline, calls.retire]) {
    call.mockReset();
    call.mockImplementation(async () => makeGoal({ id: "saved" }));
  }
  calls.figures.length = 0;
  calls.factReads = 0;
});

afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("who sees which action", () => {
  it("offers an owner Add goal, the next step and Retire goal", async () => {
    await render(GoalsPage);

    await expect.element(page.getByRole("button", { name: "Add goal", exact: true })).toBeVisible();
    const actions = page.getByTestId("goal-actions");
    await expect.element(actions.getByRole("button", { name: "Set the next step" })).toBeVisible();
    await expect.element(actions.getByRole("button", { name: "Retire goal" })).toBeVisible();
    expect(calls.factReads, "the facts are read only when the editor opens").toBe(0);
  });

  it("offers a reader who proposes Propose goal and the next step, and no Retire goal", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR })], proposer);
    await render(GoalsPage);

    await expect
      .element(page.getByRole("button", { name: "Propose goal", exact: true }))
      .toBeVisible();
    await expect
      .element(
        page.getByTestId("goal-actions").getByRole("button", { name: "Propose the next step" })
      )
      .toBeVisible();
    expect(
      page.getByRole("button", { name: /Add goal|Retire goal|Set the next step/ }).elements()
    ).toHaveLength(0);
  });

  it("offers a reader who cannot write goals no action", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR }), proposal()]);
    await render(GoalsPage);

    await expect.element(page.getByTestId("goal-proposal")).toBeVisible();
    expect(page.getByRole("button", { name: /goal|step|Accept|Decline/ }).elements()).toHaveLength(
      0
    );
    expect(page.getByTestId("goal-actions").elements()).toHaveLength(0);
  });

  it("offers no next step and no Retire goal for a proposal, which is no cell of the strip", async () => {
    goals.data = makeGoals([proposal()], owner);
    await render(GoalsPage);

    await expect.element(page.getByTestId("goal-proposal")).toBeVisible();
    expect(page.getByRole("tab").elements()).toHaveLength(0);
    expect(page.getByTestId("goal-actions").elements()).toHaveLength(0);
  });

  it("puts the button in the empty card too", async () => {
    goals.data = makeGoals([], proposer);
    await render(GoalsPage);

    await page.getByTestId("goals-empty").getByRole("button", { name: "Propose goal" }).click();

    await expect.element(editor("Propose a goal")).toBeVisible();
  });
});

describe("the goal editor", () => {
  it("lists the API's presets first, each set with its source, then every fact", async () => {
    goals.data = makeGoals([], owner);
    await render(GoalsPage);
    const sheet = await openEditor();

    const presets = sheet.getByTestId("goal-preset").elements();
    expect(presets.map((preset) => preset.textContent?.replace(/\s+/g, " ").trim())).toEqual([
      "Time in consensus range At least 70%, last 14 days",
      "Time below consensus range At most 4%, last 14 days",
      "Time above consensus range At most 25%, last 14 days",
      "CV At most 36%, last 14 days",
      "Time in consensus range At least 50%, last 14 days",
      "Time below consensus range At most 1%, last 14 days",
    ]);
    await expect.element(sheet.getByRole("heading", { name: "Consensus goals" })).toBeVisible();
    await expect
      .element(sheet.getByText("International consensus on time in range, 2019", { exact: true }))
      .toBeVisible();
    await expect
      .element(sheet.getByRole("heading", { name: "For older or high-risk adults" }))
      .toBeVisible();
    expect(sheet.getByTestId("goal-fact").elements()).toHaveLength(6);
    expect(calls.figures, "no figure is read before a fact is chosen").toHaveLength(0);
  });

  it("names a preset over one day as the last 24 hours", async () => {
    const listed = makeFacts();
    const [general] = listed.presets;
    facts.data = {
      ...listed,
      presets: [{ ...general, goals: [{ ...general.goals[0], days: 1 }] }],
    };
    goals.data = makeGoals([], owner);
    await render(GoalsPage);
    const sheet = await openEditor();

    const presets = sheet.getByTestId("goal-preset").elements();
    expect(presets.map((preset) => preset.textContent?.replace(/\s+/g, " ").trim())).toEqual([
      "Time in consensus range At least 70%, last 24 hours",
    ]);
  });

  it("shows a fact the reader cannot check as not available, with the reason", async () => {
    goals.data = makeGoals([], owner);
    await render(GoalsPage);
    const sheet = await openEditor();
    await openSection(sheet, /^Glucose/);

    const own = sheet.getByRole("button", { name: /Time in own range/ });
    await expect.element(own).toBeDisabled();
    await expect
      .element(own)
      .toHaveAccessibleDescription(/Not available\. Your access does not include ".+"\./);
    await expect.element(sheet.getByTestId("goal-unavailable")).toBeVisible();
    await expect
      .element(sheet.getByTestId("goal-fact").filter({ hasText: "Mean glucose" }))
      .toBeEnabled();
  });

  it("shows a fact the API gives a goal in force for as not available, and says what to do", async () => {
    goals.data = makeGoals([], proposer);
    const listed = makeFacts();
    facts.data = {
      ...listed,
      facts: listed.facts.map((fact, i) => (i === 0 ? { ...fact, goalInForceId: TIR } : fact)),
    };
    await render(GoalsPage);
    const sheet = await openEditor("Propose goal", "Propose a goal");
    await openSection(sheet, /^Glucose/);

    const rows = sheet.getByRole("button", { name: /Time in consensus range/ });
    await expect.element(rows.first()).toBeDisabled();
    for (const row of rows.elements()) {
      expect(row).toBeDisabled();
      expect(row).toHaveAccessibleDescription(
        "This measure has a goal in force. Propose the next step from that goal."
      );
    }
    expect(rows.elements()).toHaveLength(3);
    await expect.element(sheet.getByTestId("goal-preset").filter({ hasText: "CV" })).toBeEnabled();
  });

  it("tells a 24-hour reader that the value now is not available", async () => {
    goals.data = makeGoals([], proposer);
    facts.data = makeFacts({ historyLimited: true });
    figure.data = makeFigure({
      value: undefined,
      data: undefined,
      period: undefined,
      uncheckable: GoalUncheckableReason.HistoryLimited,
    });
    await render(GoalsPage);
    const sheet = await openEditor("Propose goal", "Propose a goal");

    await expect
      .element(sheet.getByTestId("goal-history-limited"))
      .toMatchTextContent("Your access includes only the last 24 hours.");
    await pickPreset(sheet);

    await expect
      .element(sheet.getByTestId("goal-preview-note"))
      .toMatchTextContent("24 hours only.");
    expect(sheet.getByTestId("goal-preview-value").elements()).toHaveLength(0);
  });

  it("sets an owner's goal from a preset as the API takes it, and closes", async () => {
    goals.data = makeGoals([], owner);
    await render(GoalsPage);
    const sheet = await openEditor();

    await pickPreset(sheet);
    await expect
      .element(sheet.getByTestId("goal-measure"))
      .toMatchTextContent("Time in consensus range");
    expect(sheet.getByTestId("goal-proposal-note").elements()).toHaveLength(0);
    expect(sheet.getByTestId("goal-step-note").elements()).toHaveLength(0);
    await sheet.getByRole("button", { name: "Set goal" }).click();

    await vi.waitFor(() => expect(calls.create).toHaveBeenCalledTimes(1));
    expect(calls.create).toHaveBeenCalledWith({
      dataset: "glucose_statistics",
      field: "timeInRangePercent",
      days: 14,
      comparison: GoalComparison.AtLeast,
      value: 70,
      dueOn: undefined,
    });
    await expect.element(page.getByTestId("goal-form")).not.toBeInTheDocument();
  });

  it("proposes for a reader who is not an owner, and says that an owner must accept", async () => {
    goals.data = makeGoals([], proposer);
    await render(GoalsPage);
    const sheet = await openEditor("Propose goal", "Propose a goal");

    await pickPreset(sheet, 3);
    await expect
      .element(sheet.getByTestId("goal-proposal-note"))
      .toMatchTextContent("An owner of this site must accept the goal before it is in force.");
    await sheet.getByRole("button", { name: "Propose goal" }).click();

    await vi.waitFor(() => expect(calls.create).toHaveBeenCalledTimes(1));
    expect(calls.create.mock.calls[0][0]).toMatchObject({
      field: "cv",
      comparison: GoalComparison.AtMost,
      value: 36,
    });
  });

  it("writes a custom goal: at most, a value, the days and a due date", async () => {
    goals.data = makeGoals([], owner);
    await render(GoalsPage);
    const sheet = await openEditor();

    await openSection(sheet, /^Glucose/);
    await sheet.getByTestId("goal-fact").filter({ hasText: "CV" }).click();
    await expect.element(sheet.getByRole("button", { name: "Set goal" })).toBeDisabled();
    await sheet.getByRole("radio", { name: "At most" }).click();
    await valueField().fill("33.5");
    await sheet.getByRole("radio", { name: "30 days" }).click();
    await sheet.getByLabelText("Due date (optional)").fill("2027-03-01");
    await sheet.getByRole("button", { name: "Set goal" }).click();

    await vi.waitFor(() => expect(calls.create).toHaveBeenCalledTimes(1));
    expect(calls.create).toHaveBeenCalledWith({
      dataset: "glucose_statistics",
      field: "cv",
      days: 30,
      comparison: GoalComparison.AtMost,
      value: 33.5,
      dueOn: "2027-03-01",
    });
    expect(
      sheet
        .getByRole("radio")
        .elements()
        .map((item) => item.textContent?.trim())
    ).toEqual(["At least", "At most", "7 days", "14 days", "30 days", "90 days"]);
  });

  it("sends a mmol/L reader's glucose value in mg/dL, and shows it in mmol/L", async () => {
    glucoseUnits.current = "mmol";
    goals.data = makeGoals([], owner);
    figure.data = makeFigure({
      field: "mean",
      label: "Mean glucose",
      unit: "mg/dL",
      glucose: FlagFactGlucose.Level,
      color: undefined,
      scaleMax: 250,
      range: undefined,
      value: 162,
    });
    await render(GoalsPage);
    const sheet = await openEditor();

    await openSection(sheet, /^Glucose/);
    await sheet.getByTestId("goal-fact").filter({ hasText: "Mean glucose" }).click();
    await expect.element(sheet.getByTestId("goal-unit")).toMatchTextContent("mmol/L");
    await sheet.getByRole("radio", { name: "At most" }).click();
    await valueField().fill("8.3");

    await expect.element(sheet.getByTestId("goal-preview-value")).toMatchTextContent("9");
    await expect
      .element(sheet.getByTestId("goal-preview-rule"))
      .toMatchTextContent("At most 8.3 mmol/L");
    await sheet.getByRole("button", { name: "Set goal" }).click();

    await vi.waitFor(() => expect(calls.create).toHaveBeenCalledTimes(1));
    expect(calls.create.mock.calls[0][0]).toMatchObject({ field: "mean", value: 150 });
  });

  it("sends a glucose value a mmol/L reader did not change as the API stored it", async () => {
    glucoseUnits.current = "mmol";
    const mean = {
      field: "mean",
      label: "Mean glucose",
      unit: "mg/dL",
      glucose: FlagFactGlucose.Level,
      color: undefined,
      scaleMax: 250,
      range: undefined,
    };
    goals.data = makeGoals(
      [
        makeGoal({
          id: TIR,
          ...mean,
          comparison: GoalComparison.AtMost,
          value: 161,
          steps: [],
        }),
      ],
      owner
    );
    figure.data = makeFigure({ ...mean, value: 171 });
    await render(GoalsPage);

    await page.getByRole("button", { name: "Set the next step" }).click();
    const sheet = editor("Set the next step");
    await expect.element(valueField()).toHaveValue(8.9);
    await expect
      .element(sheet.getByTestId("goal-preview-rule"))
      .toMatchTextContent("At most 8.9 mmol/L");
    await expect
      .element(sheet.getByTestId("goal-step-note"))
      .toMatchTextContent(
        "The goal in force (At most 8.9 mmol/L) moves to Past goals. Its record stays."
      );
    await sheet.getByRole("button", { name: "Set the next step" }).click();

    await vi.waitFor(() => expect(calls.next).toHaveBeenCalledTimes(1));
    expect(calls.next.mock.calls[0][0].request.value, "8.9 mmol/L converted back is 160").toBe(161);
  });

  it("sends a decimal glucose value an mg/dL reader did not change with its decimal places", async () => {
    const sd = {
      field: "sd",
      label: "SD",
      unit: "mg/dL",
      color: undefined,
      scaleMax: 100,
      range: undefined,
    };
    goals.data = makeGoals(
      [makeGoal({ id: TIR, ...sd, comparison: GoalComparison.AtMost, value: 40.5, steps: [] })],
      owner
    );
    figure.data = makeFigure({ ...sd, value: 44.2 });
    await render(GoalsPage);

    await page.getByRole("button", { name: "Set the next step" }).click();
    const sheet = editor("Set the next step");
    await expect.element(valueField()).toHaveValue(40.5);
    await sheet.getByRole("button", { name: "Set the next step" }).click();

    await vi.waitFor(() => expect(calls.next).toHaveBeenCalledTimes(1));
    expect(calls.next.mock.calls[0][0].request.value).toBe(40.5);
  });

  it("previews the value now beside the goal's pin with a dashed head, and states no judgement", async () => {
    goals.data = makeGoals([], owner);
    await render(GoalsPage);
    const sheet = await openEditor();

    await pickPreset(sheet);

    const preview = sheet.getByTestId("goal-preview");
    await expect
      .element(preview)
      .toMatchTextContent("Time in consensus range, 70–180 mg/dL, last 14 days");
    await expect.element(preview.getByTestId("goal-preview-value")).toMatchTextContent("54");
    await expect.element(preview).toMatchTextContent("% now");
    await expect.element(preview.getByTestId("goal-pin")).toHaveAttribute("data-head", "dashed");
    await expect
      .element(preview.getByTestId("goal-preview-rule"))
      .toMatchTextContent("At least 70%");
    expect(preview.element().textContent).not.toMatch(/met|below the goal|above the goal/i);
    expect(calls.figures.at(-1)).toEqual({
      dataset: "glucose_statistics",
      field: "timeInRangePercent",
      days: 14,
    });

    await sheet.getByRole("radio", { name: "30 days" }).click();
    await vi.waitFor(() => expect(calls.figures.at(-1)?.days).toBe(30));
  });

  it("says in the preview when the data is too little", async () => {
    goals.data = makeGoals([], owner);
    figure.data = makeFigure({ data: GoalFigureData.TooLittleData, coverage: 41 });
    await render(GoalsPage);
    const sheet = await openEditor();

    await pickPreset(sheet);

    await expect
      .element(sheet.getByTestId("goal-preview-note"))
      .toMatchTextContent("Too little data. The sensor data covers 41% of the last 14 days.");
  });

  it("shows the API's error at the field it names, and keeps the sheet open", async () => {
    goals.data = makeGoals([], owner);
    calls.create.mockRejectedValue(
      rejection(400, {
        fields: {
          value: ["Send a value of Time in consensus range from 0 to 100."],
          days: ["Send the last N days as a whole number, 1 to 90."],
        },
      })
    );
    await render(GoalsPage);
    const sheet = await openEditor();

    await pickPreset(sheet);
    await valueField().fill("140");
    await sheet.getByRole("button", { name: "Set goal" }).click();

    const alerts = sheet.getByRole("alert");
    await expect.element(alerts.first()).toBeVisible();
    expect(alerts.elements().map((alert) => [alert.id, alert.textContent])).toEqual([
      ["goal-value-error", "Send a value of Time in consensus range from 0 to 100."],
      ["goal-days-error", "Send the last N days as a whole number, 1 to 90."],
    ]);
    await expect.element(valueField()).toHaveAttribute("aria-invalid", "true");
    await expect.element(valueField()).toHaveAttribute("aria-describedby", "goal-value-error");
    expect(sheet.getByTestId("goal-save-error").elements()).toHaveLength(0);
  });

  it("shows a 409 as its own sentence beside the button", async () => {
    goals.data = makeGoals([], proposer);
    calls.create.mockRejectedValue(rejection(409, { code: "goal_active_for_fact" }));
    await render(GoalsPage);
    const sheet = await openEditor("Propose goal", "Propose a goal");

    await pickPreset(sheet);
    await sheet.getByRole("button", { name: "Propose goal" }).click();

    await expect
      .element(sheet.getByTestId("goal-save-error"))
      .toMatchTextContent(
        "This measure has a goal in force. Propose the next step from that goal."
      );
  });

  it("shows a message for a field the form does not have beside the button", async () => {
    goals.data = makeGoals([], owner);
    calls.create.mockRejectedValue(
      rejection(400, { fields: { tenant: ["The site cannot take this goal."] } })
    );
    await render(GoalsPage);
    const sheet = await openEditor();

    await pickPreset(sheet);
    await sheet.getByRole("button", { name: "Set goal" }).click();

    await expect
      .element(sheet.getByTestId("goal-save-error"))
      .toMatchTextContent("The site cannot take this goal.");
  });

  it("goes back to the list of facts on Change, and starts again each time it opens", async () => {
    goals.data = makeGoals([], owner);
    await render(GoalsPage);
    const sheet = await openEditor();

    await pickPreset(sheet);
    await sheet.getByRole("button", { name: "Change" }).click();
    await expect.element(sheet.getByTestId("goal-facts")).toBeVisible();

    await pickPreset(sheet);
    await sheet.getByRole("button", { name: "Cancel" }).click();
    await expect.element(page.getByTestId("goal-form")).not.toBeInTheDocument();
    const again = await openEditor();
    await expect.element(again.getByTestId("goal-facts")).toBeVisible();
  });
});

describe("the next step of a goal", () => {
  it("opens the editor on the goal's own fact and terms, and sends the step to the goal it follows", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR, days: 21 })], owner);
    await render(GoalsPage);

    await page.getByRole("button", { name: "Set the next step" }).click();
    const sheet = editor("Set the next step");
    await expect
      .element(sheet.getByTestId("goal-measure"))
      .toMatchTextContent("Time in consensus range");
    expect(sheet.getByTestId("goal-facts").elements()).toHaveLength(0);
    expect(sheet.getByRole("button", { name: "Change" }).elements()).toHaveLength(0);
    await expect.element(valueField()).toHaveValue(60);
    await expect.element(sheet.getByRole("radio", { name: "21 days" })).toBeChecked();
    expect(calls.factReads, "a next step reads no fact list").toBe(0);

    await overlayFocused();
    await valueField().fill("65");
    await sheet.getByRole("button", { name: "Set the next step" }).click();

    await vi.waitFor(() => expect(calls.next).toHaveBeenCalledTimes(1));
    expect(calls.next).toHaveBeenCalledWith({
      goalId: TIR,
      request: { days: 21, comparison: GoalComparison.AtLeast, value: 65, dueOn: undefined },
    });
    expect(calls.create).not.toHaveBeenCalled();
  });

  it("names a goal over one day with day, not days, in the choices and the preview", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR, days: 1 })], owner);
    await render(GoalsPage);

    await page.getByRole("button", { name: "Set the next step" }).click();
    const sheet = editor("Set the next step");

    await expect.element(sheet.getByRole("radio", { name: "1 day", exact: true })).toBeChecked();
    await expect
      .element(sheet.getByRole("radio", { name: "14 days", exact: true }))
      .not.toBeChecked();
    await expect.element(sheet.getByTestId("goal-preview")).toMatchTextContent(/last 1 day\b/);
  });

  it("is a proposal for a reader who is not an owner, and shows a 409 where the reader acted", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR })], proposer);
    calls.next.mockRejectedValue(rejection(409, { code: "goal_predecessor_replaced" }));
    await render(GoalsPage);

    await page.getByRole("button", { name: "Propose the next step" }).click();
    const sheet = editor("Propose the next step");
    await expect.element(sheet.getByTestId("goal-proposal-note")).toBeVisible();
    expect(sheet.getByTestId("goal-step-note").elements()).toHaveLength(0);
    await sheet.getByRole("button", { name: "Propose the next step" }).click();

    await expect
      .element(sheet.getByTestId("goal-save-error"))
      .toMatchTextContent("The goal that this step follows is no longer in force.");
  });
});

describe("the next step of a goal the reader's access does not include", () => {
  const unchecked = () =>
    makeGoal({
      id: TIR,
      progress: undefined,
      uncheckable: GoalUncheckableReason.MissingScope,
      missingScope: "therapy.read",
    });

  it("is not offered to a reader who proposes, with the reason beside the button", async () => {
    goals.data = makeGoals([unchecked()], proposer);
    await render(GoalsPage);

    const next = page
      .getByTestId("goal-actions")
      .getByRole("button", { name: "Propose the next step" });
    await expect.element(next).toBeDisabled();
    await expect
      .element(next)
      .toHaveAccessibleDescription(/^Not available\. Your access does not include ".+"\.$/);
    await expect.element(page.getByTestId("goal-no-next-step")).toBeVisible();
  });

  it("is not offered to an owner either, who can still retire the goal", async () => {
    goals.data = makeGoals([unchecked()], owner);
    await render(GoalsPage);

    const actions = page.getByTestId("goal-actions");
    await expect.element(actions.getByRole("button", { name: "Set the next step" })).toBeDisabled();
    await expect.element(actions.getByRole("button", { name: "Retire goal" })).toBeEnabled();
  });

  it("is offered, with no reason, for a goal the reader cannot check for another reason", async () => {
    goals.data = makeGoals(
      [
        makeGoal({
          id: TIR,
          progress: undefined,
          uncheckable: GoalUncheckableReason.HistoryLimited,
        }),
      ],
      proposer
    );
    await render(GoalsPage);

    await expect
      .element(
        page.getByTestId("goal-actions").getByRole("button", { name: "Propose the next step" })
      )
      .toBeEnabled();
    expect(page.getByTestId("goal-no-next-step").elements()).toHaveLength(0);
  });
});

describe("an owner on a credential that cannot act as owner", () => {
  it("is told to sign in to set goals, beside the button that proposes", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR })], {
      ...proposer,
      cannotSet: GoalSetRefusal.OwnerNeedsOwnSession,
    });
    await render(GoalsPage);

    await expect
      .element(page.getByRole("button", { name: "Propose goal", exact: true }))
      .toBeVisible();
    await expect
      .element(page.getByTestId("goal-cannot-set"))
      .toMatchTextContent("You are an owner of this site. To set goals, sign in to this site.");
  });

  it("is a note no other reader gets", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR })], proposer);
    await render(GoalsPage);

    await expect
      .element(page.getByRole("button", { name: "Propose goal", exact: true }))
      .toBeVisible();
    expect(page.getByTestId("goal-cannot-set").elements()).toHaveLength(0);
  });
});

describe("a proposal", () => {
  it("shows above the strip with who proposed it and when", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR }), proposal()], owner);
    await render(GoalsPage);

    const row = page.getByTestId("goal-proposal");
    await expect
      .element(row)
      .toMatchTextContent("Dr. Lena Ortiz proposed a goal for Time above range, over 180 mg/dL.");
    await expect.element(row).toMatchTextContent("At most 30%");
    await expect
      .element(row)
      .toMatchTextContent(`Proposed ${formatMediumDate("2026-11-20T09:00:00Z")}`);
    const strip = page.getByRole("tablist", { name: "Goals" }).element();
    expect(
      row.element().compareDocumentPosition(strip) & Node.DOCUMENT_POSITION_FOLLOWING
    ).toBeTruthy();
  });

  it("lets an owner accept it", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR }), proposal()], owner);
    await render(GoalsPage);

    const row = page.getByTestId("goal-proposal");
    await expect
      .element(row.getByTestId("goal-proposal-status"))
      .toMatchTextContent("Waiting for your answer");
    await row.getByRole("button", { name: "Accept" }).click();

    await vi.waitFor(() => expect(calls.accept).toHaveBeenCalledWith(TAR));
    expect(calls.decline).not.toHaveBeenCalled();
    expect(
      page.getByRole("alertdialog").elements(),
      "a proposal that ends no goal asks nothing"
    ).toHaveLength(0);
  });

  it("says that a next step is one, with the terms of the goal it follows", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR }), nextStep()], owner);
    await render(GoalsPage);

    await expect
      .element(page.getByTestId("goal-proposal"))
      .toMatchTextContent(
        "Dr. Lena Ortiz proposed the next step of the goal for Time in consensus range, 70–180 mg/dL (At least 60%). Next step: At least 65%, for the last 14 days."
      );
  });

  it("asks an owner before it accepts a next step, and says that the goal in force moves to Past goals", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR }), nextStep()], owner);
    await render(GoalsPage);
    const row = page.getByTestId("goal-proposal");

    await row.getByRole("button", { name: "Accept" }).click();
    const confirm = page.getByRole("alertdialog", { name: "Accept this next step?" });
    await expect
      .element(confirm)
      .toMatchTextContent(
        "Time in consensus range, 70–180 mg/dL: At least 65%. The goal in force (At least 60%) moves to Past goals. Its record stays."
      );
    expect(calls.accept).not.toHaveBeenCalled();

    await confirm.getByRole("button", { name: "Cancel" }).click();
    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    expect(calls.accept).not.toHaveBeenCalled();

    await row.getByRole("button", { name: "Accept" }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Accept" }).click();
    await vi.waitFor(() => expect(calls.accept).toHaveBeenCalledWith(CV));
    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
  });

  it("shows a refused accept of a next step at the proposal, after the confirmation", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR }), nextStep()], owner);
    calls.accept.mockRejectedValue(rejection(409, { code: "goal_predecessor_replaced" }));
    await render(GoalsPage);
    const row = page.getByTestId("goal-proposal");

    await row.getByRole("button", { name: "Accept" }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Accept" }).click();

    await expect
      .element(row.getByRole("alert"))
      .toMatchTextContent("The goal that this step follows is no longer in force.");
    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
  });

  it("lets an owner decline it", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR }), proposal()], owner);
    await render(GoalsPage);

    await page.getByTestId("goal-proposal").getByRole("button", { name: "Decline" }).click();

    await vi.waitFor(() => expect(calls.decline).toHaveBeenCalledWith(TAR));
    expect(calls.accept).not.toHaveBeenCalled();
  });

  it("disables Accept with the reason when the API says the proposal cannot be accepted, and keeps Decline", async () => {
    goals.data = makeGoals(
      [
        makeGoal({ id: TIR }),
        proposal({ canAccept: false, cannotAccept: GoalAcceptRefusal.FactHasActiveGoal }),
        proposal({
          id: CV,
          field: "cv",
          label: "CV",
          range: undefined,
          previousGoalId: "gone",
          canAccept: false,
          cannotAccept: GoalAcceptRefusal.PredecessorReplaced,
        }),
      ],
      owner
    );
    await render(GoalsPage);

    const rows = page.getByTestId("goal-proposal");
    await expect.element(rows.first().getByRole("button", { name: "Accept" })).toBeDisabled();
    await expect.element(rows.first().getByRole("button", { name: "Decline" })).toBeEnabled();
    expect(
      rows
        .elements()
        .map((row) => row.querySelector("[data-testid='goal-cannot-accept']")?.textContent?.trim())
    ).toEqual([
      "You cannot accept this proposal. This measure has a goal in force.",
      "You cannot accept this step. The goal that it follows is no longer in force.",
    ]);
    await expect
      .element(rows.first().getByRole("button", { name: "Accept" }))
      .toHaveAttribute("aria-describedby", `goal-cannot-accept-${TAR}`);
  });

  it("shows a reader who is not an owner that it waits, with no answer", async () => {
    goals.data = makeGoals(
      [makeGoal({ id: TIR }), proposal({ proposedBy: { subjectId: VIEWER, name: "Sam Reader" } })],
      proposer
    );
    await render(GoalsPage);

    const row = page.getByTestId("goal-proposal");
    await expect
      .element(row.getByTestId("goal-proposal-status"))
      .toMatchTextContent("Waiting for an owner of this site to answer");
    await expect.element(row).toMatchTextContent("You proposed a goal for Time above range");
    expect(row.getByRole("button").elements()).toHaveLength(0);
  });

  it("shows a refused answer at the proposal", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR }), proposal()], owner);
    calls.accept.mockRejectedValue(rejection(409, { code: "goal_active_for_fact" }));
    calls.decline.mockRejectedValue(rejection(409, { code: "goal_wrong_state" }));
    await render(GoalsPage);
    const row = page.getByTestId("goal-proposal");

    await row.getByRole("button", { name: "Accept" }).click();
    await expect
      .element(row.getByRole("alert"))
      .toMatchTextContent("This measure has a goal in force. Set the next step from that goal.");

    await row.getByRole("button", { name: "Decline" }).click();
    await expect
      .element(row.getByRole("alert"))
      .toMatchTextContent("The goal changed after this page got it. Try again.");
  });

  it("shows the proposer a decline in the goal's record, in Past goals", async () => {
    goals.data = makeGoals(
      [
        proposal({
          state: GoalState.Declined,
          endedAt: "2026-11-22T09:00:00Z",
          proposedBy: { subjectId: VIEWER, name: "Sam Reader" },
          record: [
            {
              kind: GoalEventKind.Declined,
              subjectId: CLINICIAN,
              name: "Alex Owner",
              at: "2026-11-22T09:00:00Z",
            },
            {
              kind: GoalEventKind.Proposed,
              subjectId: VIEWER,
              name: "Sam Reader",
              at: "2026-11-20T09:00:00Z",
            },
          ],
        }),
      ],
      proposer
    );
    await render(GoalsPage);

    await page.getByRole("button", { name: "Past goals (1)" }).click();

    const sheet = page.getByRole("dialog", { name: "Past goals" });
    await sheet.getByText("Record", { exact: true }).click();
    const record = sheet.getByTestId("goal-record");
    await expect.element(record).toMatchTextContent("Alex Owner declined a goal: At most 30%.");
    await expect.element(record).toMatchTextContent("You proposed a goal: At most 30%.");
  });
});

describe("retiring a goal", () => {
  it("asks an owner to confirm, then retires the selected goal", async () => {
    await render(GoalsPage);

    await page.getByRole("button", { name: "Retire goal" }).click();
    const confirm = page.getByRole("alertdialog", { name: "Retire this goal?" });
    await expect
      .element(confirm)
      .toMatchTextContent("The goal moves to Past goals. Its record stays.");
    expect(calls.retire).not.toHaveBeenCalled();
    await confirm.getByRole("button", { name: "Retire goal" }).click();

    await vi.waitFor(() => expect(calls.retire).toHaveBeenCalledWith(TIR));
    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
  });

  it("moves on to another goal when the retired goal leaves the strip", async () => {
    const retired = above({ state: GoalState.Retired, endedAt: "2026-11-29T12:00:00Z" });
    goals.data = makeGoals([makeGoal({ id: TIR }), above()], owner);
    calls.retire.mockImplementation(
      refreshing(() => makeGoals([makeGoal({ id: TIR }), retired], owner), retired)
    );
    await render(GoalsPage);

    await page.getByRole("tab", { name: /Time above range/ }).click();
    await expect
      .element(page.getByRole("tab", { name: /Time above range/ }))
      .toHaveAttribute("aria-selected", "true");
    await page.getByRole("button", { name: "Retire goal" }).click();
    const confirm = page.getByRole("alertdialog", { name: "Retire this goal?" });
    await expect
      .element(confirm)
      .toMatchTextContent("Time above range, over 180 mg/dL: At most 25%.");
    await confirm.getByRole("button", { name: "Retire goal" }).click();

    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    await expect
      .element(page.getByRole("tab", { name: /Time in consensus range/ }))
      .toHaveAttribute("aria-selected", "true");
    expect(page.getByRole("tab").elements()).toHaveLength(1);
    await expect
      .element(page.getByTestId("goal-trajectory").getByTestId("report-layered-chart"))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Past goals (1)" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Add goal", exact: true })).toBeEnabled();
    await page.getByRole("button", { name: "Set the next step" }).click();
    await expect.element(editor("Set the next step")).toBeVisible();
  });

  it("does not retire on Cancel", async () => {
    await render(GoalsPage);

    await page.getByRole("button", { name: "Retire goal" }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Cancel" }).click();

    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    expect(calls.retire).not.toHaveBeenCalled();
  });

  it("shows a refusal in the confirmation, and keeps it open", async () => {
    calls.retire.mockRejectedValue(rejection(409, { code: "goal_wrong_state" }));
    await render(GoalsPage);

    await page.getByRole("button", { name: "Retire goal" }).click();
    const confirm = page.getByRole("alertdialog", { name: "Retire this goal?" });
    await confirm.getByRole("button", { name: "Retire goal" }).click();

    await expect
      .element(confirm.getByRole("alert"))
      .toMatchTextContent("The goal changed after this page got it. Try again.");
  });
});

// Each write here changes the page's state as soon as its command returns, with the goals the command refreshed
// already on the page and a new goal's panel, and its chart, just mounted.
/**
 * Short, so a page that hangs on the swap of the selected goal (#4753) fails its test and not the
 * run.
 */
const NEXT_STEP_TIMEOUT_MS = 10_000;

describe("a write whose refresh puts another goal in the panel", () => {
  it("closes the sheet on the goal an owner set, selects it, and keeps every control", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR })], owner);
    calls.create.mockImplementation(
      refreshing(() => makeGoals([makeGoal({ id: TIR }), above()], owner), above())
    );
    await render(GoalsPage);
    const sheet = await openEditor();

    await pickPreset(sheet, 2);
    await sheet.getByRole("button", { name: "Set goal" }).click();

    await expect.poll(() => page.getByRole("dialog").elements().length, { timeout: 5000 }).toBe(0);
    await expect
      .element(page.getByRole("tab", { name: /Time above range/ }))
      .toHaveAttribute("aria-selected", "true");
    expect(page.getByRole("tab").elements()).toHaveLength(2);
    await expect
      .element(page.getByTestId("goal-trajectory").getByTestId("report-layered-chart"))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Add goal", exact: true })).toBeEnabled();
    await page.getByTestId("goal-actions").getByRole("button", { name: "Retire goal" }).click();
    await expect
      .element(page.getByRole("alertdialog", { name: "Retire this goal?" }))
      .toMatchTextContent("Time above range");
  });

  it(
    "closes the sheet on the next step an owner set, which takes the place of the goal it follows",
    async () => {
      const reached = makeGoal({
        id: TIR,
        state: GoalState.Reached,
        endedAt: "2026-11-29T12:00:00Z",
      });
      const step = nextStep({
        state: GoalState.Active,
        agreedAt: "2026-11-29T12:00:00Z",
        cannotAccept: GoalAcceptRefusal.NotProposed,
      });
      goals.data = makeGoals([makeGoal({ id: TIR })], owner);
      calls.next.mockImplementation(refreshing(() => makeGoals([reached, step], owner), step));
      await render(GoalsPage);

      await page.getByRole("button", { name: "Set the next step" }).click();
      const sheet = editor("Set the next step");
      await overlayFocused();
      await valueField().fill("65");
      await sheet.getByRole("button", { name: "Set the next step" }).click();

      await expect
        .poll(() => page.getByRole("dialog").elements().length, { timeout: 5000 })
        .toBe(0);
      await expect
        .element(page.getByRole("tab", { name: /Time in consensus range/ }))
        .toHaveAttribute("aria-selected", "true");
      expect(page.getByRole("tab").elements()).toHaveLength(1);
      await expect.element(page.getByRole("button", { name: "Past goals (1)" })).toBeVisible();
      await expect
        .element(
          page.getByTestId("goal-actions").getByRole("button", { name: "Set the next step" })
        )
        .toBeEnabled();
      await page.getByRole("button", { name: "Add goal", exact: true }).click();
      await expect.element(editor("Add a goal")).toBeVisible();
    },
    NEXT_STEP_TIMEOUT_MS
  );

  it("takes an accepted proposal off the list, selects it in the strip, and keeps every control", async () => {
    const accepted = proposal({
      state: GoalState.Active,
      agreedAt: "2026-11-29T12:00:00Z",
      canAccept: false,
      cannotAccept: GoalAcceptRefusal.NotProposed,
    });
    goals.data = makeGoals([makeGoal({ id: TIR }), proposal()], owner);
    calls.accept.mockImplementation(
      refreshing(() => makeGoals([makeGoal({ id: TIR }), accepted], owner), accepted)
    );
    await render(GoalsPage);

    await page.getByTestId("goal-proposal").getByRole("button", { name: "Accept" }).click();

    await expect
      .poll(() => page.getByTestId("goal-proposal").elements().length, { timeout: 5000 })
      .toBe(0);
    await expect
      .element(page.getByRole("tab", { name: /Time above range/ }))
      .toHaveAttribute("aria-selected", "true");
    expect(page.getByRole("tab").elements()).toHaveLength(2);
    await expect
      .element(page.getByTestId("goal-trajectory").getByTestId("report-layered-chart"))
      .toBeVisible();
    await page
      .getByTestId("goal-actions")
      .getByRole("button", { name: "Set the next step" })
      .click();
    await expect.element(editor("Set the next step")).toBeVisible();
  });

  it(
    "accepts a next step after the confirmation, and the step takes the place of the goal it follows",
    async () => {
      const reached = makeGoal({
        id: TIR,
        state: GoalState.Reached,
        endedAt: "2026-11-29T12:00:00Z",
      });
      const step = nextStep({
        state: GoalState.Active,
        agreedAt: "2026-11-29T12:00:00Z",
        cannotAccept: GoalAcceptRefusal.NotProposed,
      });
      goals.data = makeGoals([makeGoal({ id: TIR }), nextStep()], owner);
      calls.accept.mockImplementation(refreshing(() => makeGoals([reached, step], owner), step));
      await render(GoalsPage);

      await page.getByTestId("goal-proposal").getByRole("button", { name: "Accept" }).click();
      await page
        .getByRole("alertdialog", { name: "Accept this next step?" })
        .getByRole("button", { name: "Accept" })
        .click();

      await expect
        .poll(() => page.getByTestId("goal-proposal").elements().length, { timeout: 5000 })
        .toBe(0);
      await expect
        .poll(() => page.getByRole("alertdialog").elements().length, { timeout: 5000 })
        .toBe(0);
      expect(page.getByRole("tab").elements()).toHaveLength(1);
      await expect.element(page.getByRole("button", { name: "Past goals (1)" })).toBeVisible();
      await page.getByTestId("goal-actions").getByRole("button", { name: "Retire goal" }).click();
      await expect
        .element(page.getByRole("alertdialog", { name: "Retire this goal?" }))
        .toBeVisible();
    },
    NEXT_STEP_TIMEOUT_MS
  );

  it("takes a declined proposal off the list, and keeps the goal in force and its controls", async () => {
    const declined = proposal({
      state: GoalState.Declined,
      endedAt: "2026-11-29T12:00:00Z",
      canAccept: false,
    });
    goals.data = makeGoals([makeGoal({ id: TIR }), proposal()], owner);
    calls.decline.mockImplementation(
      refreshing(() => makeGoals([makeGoal({ id: TIR }), declined], owner), declined)
    );
    await render(GoalsPage);

    await page.getByTestId("goal-proposal").getByRole("button", { name: "Decline" }).click();

    await expect
      .poll(() => page.getByTestId("goal-proposal").elements().length, { timeout: 5000 })
      .toBe(0);
    await expect.element(page.getByRole("button", { name: "Past goals (1)" })).toBeVisible();
    await expect
      .element(page.getByTestId("goal-actions").getByRole("button", { name: "Retire goal" }))
      .toBeEnabled();
  });
});
