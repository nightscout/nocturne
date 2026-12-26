import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import { page as pageState } from "$app/state";
import RuleBuilderLeafEditor from "./RuleBuilderLeafEditor.svelte";

const forecast = vi.hoisted(() => ({ missingSetting: null as string | null }));
const fluid = vi.hoisted(() => ({ latest: [] as unknown[] | undefined }));

vi.mock("#lib/api/generated/fluidIntakes.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getFluidIntakes: () => remoteQuery(() => fluid.latest) };
});

vi.mock("#lib/api/predictions.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getPredictionStatus: () =>
      remoteQuery(() => ({
        available: true,
        source: "OrefWasm",
        missingSetting: forecast.missingSetting,
      })),
  };
});

vi.mock("#lib/api/generated/trackers.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getDefinitions: () => remoteQuery(() => []) };
});
import {
  AlertLimitFact,
  AlertWindowExtreme,
  buildBody,
  defaultPayload,
  ForecastCurve,
  parseRule,
  SensorState,
  type ConditionNode,
} from "./types";
import { flushSync } from "svelte";
import { AlertConditionType } from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";

describe("RuleBuilderLeafEditor is_active", () => {
  it("shows a stored leaf missing is_active as off, as the engines read it", async () => {
    const state = parseRule({
      name: "Stored",
      conditionType: AlertConditionType.PumpSuspended,
      conditionParams: { for_minutes: 30 },
    });
    const leaf = state.condition!.composite!.conditions[0];

    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect.element(page.getByRole("switch")).not.toBeChecked();
    await expect.element(page.getByText("inactive")).toBeVisible();
  });

  it("shows a new leaf as on, as it is stored", async () => {
    const leaf = defaultPayload("pump_state");

    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect.element(page.getByRole("switch")).toBeChecked();
    await expect.element(page.getByText("active", { exact: true })).toBeVisible();
    expect(leaf.pump_state?.is_active).toBe(true);
  });
});

describe("RuleBuilderLeafEditor inactive conditions", () => {
  it("drops the minutes when a condition is made inactive, which reads none", async () => {
    const leaf: ConditionNode = $state({
      type: "pump_suspended",
      pump_suspended: { is_active: true, for_minutes: 30 },
    });
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });
    await expect
      .element(page.getByRole("spinbutton", { name: "Minutes, optional" }))
      .toHaveValue(30);

    await page.getByRole("switch", { name: "Active" }).click();

    await expect.element(page.getByText("inactive")).toBeVisible();
    expect(leaf.pump_suspended).toEqual({ is_active: false, for_minutes: undefined });
  });
});

describe("RuleBuilderLeafEditor time since last fluid", () => {
  afterEach(() => {
    fluid.latest = [];
  });

  it("says the condition is not true while there are no fluid records", async () => {
    fluid.latest = [];

    await render(RuleBuilderLeafEditor, {
      props: { node: defaultPayload("time_since_last_fluid") },
    });

    await expect.element(page.getByTestId("fluid-no-data")).toBeVisible();
  });

  it("says nothing once a fluid record exists or while none can be read", async () => {
    fluid.latest = [{ id: "a", volumeMl: 250 }];
    const { unmount } = await render(RuleBuilderLeafEditor, {
      props: { node: defaultPayload("time_since_last_fluid") },
    });
    await expect.element(page.getByLabelText("Minutes")).toBeVisible();
    expect(page.getByTestId("fluid-no-data").elements()).toHaveLength(0);
    unmount();

    fluid.latest = undefined;
    await render(RuleBuilderLeafEditor, {
      props: { node: defaultPayload("time_since_last_fluid") },
    });
    await expect.element(page.getByLabelText("Minutes")).toBeVisible();
    expect(page.getByTestId("fluid-no-data").elements()).toHaveLength(0);
  });
});

describe("RuleBuilderLeafEditor insulin and carbs with no records", () => {
  it("says a rule on insulin waits, and where to change that", async () => {
    await render(RuleBuilderLeafEditor, { props: { node: defaultPayload("iob") } });

    const note = page.getByTestId("iob-no-data");
    await expect.element(note).toMatchTextContent(/8 hours.*the rule waits/);
    await expect.element(note).toMatchTextContent(/Advanced.*When data is missing/);
    await expect.element(page.getByTestId("cob-no-data")).not.toBeInTheDocument();
  });

  it.each(["resolve", "snooze"] as const)(
    "says only that the insulin condition is not true in %s conditions, which that setting does not change",
    async (purpose) => {
      await render(RuleBuilderLeafEditor, { props: { node: defaultPayload("iob"), purpose } });

      const note = page.getByTestId("iob-no-data");
      await expect.element(note).toMatchTextContent(/this condition is not true/);
      await expect.element(note).not.toMatchTextContent(/Advanced/);
    }
  );

  it("says a condition on carbs counts 0 g", async () => {
    await render(RuleBuilderLeafEditor, { props: { node: defaultPayload("cob") } });

    await expect.element(page.getByTestId("cob-no-data")).toMatchTextContent(/counts 0 g/);
    await expect.element(page.getByTestId("iob-no-data")).not.toBeInTheDocument();
  });

  it("says nothing under a condition that shares their inputs", async () => {
    await render(RuleBuilderLeafEditor, { props: { node: defaultPayload("reservoir") } });

    await expect.element(page.getByRole("spinbutton", { name: "Value" })).toBeVisible();
    await expect.element(page.getByTestId("iob-no-data")).not.toBeInTheDocument();
    await expect.element(page.getByTestId("cob-no-data")).not.toBeInTheDocument();
  });
});

describe("saving is_active", () => {
  it("saves false for a stored leaf missing it", () => {
    const state = parseRule({
      name: "Stored",
      conditionType: AlertConditionType.StateSpanActive,
      conditionParams: { category: "Override" },
    });
    expect(buildBody(state).conditionParams).toEqual({
      schema_version: 2,
      category: "Override",
      is_active: false,
    });
  });

  it("saves true for a new leaf", () => {
    const state = parseRule(null);
    state.condition!.composite!.conditions = [defaultPayload("sleep_session_active")];
    expect(buildBody(state).conditionParams).toEqual({ schema_version: 2, is_active: true });
  });
});

describe("RuleBuilderLeafEditor emptied numbers", () => {
  it.each<[string, ConditionNode, (n: ConditionNode) => number | null | undefined, number]>([
    [
      "Value",
      { type: "threshold", threshold: { operator: "<", value: 70 } },
      (n) => n.threshold?.value,
      70,
    ],
    [
      "Minutes",
      { type: "predicted", predicted: { operator: "<", value: 70, within_minutes: 30 } },
      (n) => n.predicted?.within_minutes,
      30,
    ],
    [
      "Clear margin",
      { type: "threshold", threshold: { operator: "<", value: 70, clear_margin: 5 } },
      (n) => n.threshold?.clear_margin,
      5,
    ],
    [
      "Offset",
      {
        type: "threshold",
        threshold: { operator: "<", value_from: { fact: AlertLimitFact.TargetLow, offset: 10 } },
      },
      (n) => n.threshold?.value_from?.offset,
      10,
    ],
    [
      "Value",
      { type: "rate_of_change", rate_of_change: { operator: "<=", value: -2 } },
      (n) => n.rate_of_change?.value,
      -2,
    ],
    [
      "Hours",
      {
        type: "tracker_age",
        tracker_age: { tracker_definition_id: "a", operator: ">=", minutes: 1440 },
      },
      (n) => n.tracker_age?.minutes,
      1440,
    ],
  ])("keeps the stored %s and shows it again", async (label, start, stored, expected) => {
    const node = $state(start);
    await render(RuleBuilderLeafEditor, { props: { node } });
    const input = page.getByRole("spinbutton", { name: label, exact: true });
    const shown = (input.element() as HTMLInputElement).value;

    await input.fill("");

    expect(stored(node)).toBe(expected);
    await expect.element(input).toHaveAttribute("aria-invalid", "true");
    (input.element() as HTMLInputElement).blur();
    await expect.element(input).toHaveValue(Number(shown));
    expect(stored(node)).toBe(expected);
  });

  it("leaves the text alone while a person types, and stores each number", async () => {
    glucoseUnits.current = "mmol";
    try {
      const node: ConditionNode = $state({
        type: "threshold",
        threshold: { operator: "<", value: 72 },
      });
      await render(RuleBuilderLeafEditor, { props: { node } });
      const input = page.getByRole("spinbutton", { name: "Value" });

      await input.fill("3.04");

      expect(node.threshold?.value).toBe(55);
      await expect.element(input).toHaveValue(3.04);
      (input.element() as HTMLInputElement).blur();
      await expect.element(input).toHaveValue(3.1);
    } finally {
      glucoseUnits.current = "mg/dl";
    }
  });

  it("clears the optional minutes, which a condition can go without", async () => {
    const node: ConditionNode = $state({
      type: "pump_suspended",
      pump_suspended: { is_active: true, for_minutes: 30 },
    });
    await render(RuleBuilderLeafEditor, { props: { node } });

    await page.getByRole("spinbutton", { name: "Minutes, optional" }).fill("");

    expect(node.pump_suspended?.for_minutes).toBeUndefined();
  });
});

describe("RuleBuilderLeafEditor limits out of reach", () => {
  const note = () => page.getByTestId("limit-out-of-reach");

  it("warns while the limit is one that sensors do not report", async () => {
    const node: ConditionNode = $state({
      type: "threshold",
      threshold: { operator: "<", value: 70 },
    });
    await render(RuleBuilderLeafEditor, { props: { node } });
    const input = page.getByRole("spinbutton", { name: "Value" });
    await expect.element(input).toBeVisible();
    expect(note().elements()).toHaveLength(0);

    await input.fill("0");
    await expect
      .element(note())
      .toMatchTextContent("Most sensors report glucose from 40 to 400 mg/dL.");

    await input.fill("55");
    await expect.element(note()).not.toBeInTheDocument();
  });

  it.each<ConditionNode>([
    { type: "predicted", predicted: { operator: "<", value: 4, within_minutes: 30 } },
    { type: "eventual_glucose", eventual_glucose: { operator: "<", value: 4 } },
    {
      type: "glucose_extreme",
      glucose_extreme: {
        of: AlertWindowExtreme.Min,
        operator: "<",
        value: 4,
        window_minutes: 15,
      },
    },
    {
      type: "glucose_count",
      glucose_count: {
        reading: { operator: "<", value: 4 },
        count: { operator: ">=", value: 1 },
        window_minutes: 15,
      },
    },
  ])("warns on $type", async (node) => {
    await render(RuleBuilderLeafEditor, { props: { node } });
    await expect.element(note()).toBeVisible();
  });

  it("does not warn on a limit that comes from the target", async () => {
    await render(RuleBuilderLeafEditor, {
      props: {
        node: {
          type: "threshold",
          threshold: { operator: "<", value_from: { fact: AlertLimitFact.TargetLow, offset: -10 } },
        },
      },
    });
    await expect.element(page.getByRole("spinbutton", { name: "Offset" })).toBeVisible();
    expect(note().elements()).toHaveLength(0);
  });
});

describe("RuleBuilderLeafEditor clear margin", () => {
  it("shows a set margin in the display unit and stores what is typed in mg/dL", async () => {
    glucoseUnits.current = "mmol";
    try {
      const leaf: ConditionNode = {
        type: "threshold",
        threshold: { operator: "<", value: 72, clear_margin: 18 },
      };
      await render(RuleBuilderLeafEditor, { props: { node: leaf } });

      const input = page.getByRole("spinbutton", { name: "Clear margin" });
      await expect.element(input).toHaveValue(1);
      await input.fill("0.5");
      expect(leaf.threshold?.clear_margin).toBeCloseTo(9, 0);
    } finally {
      glucoseUnits.current = "mg/dl";
    }
  });

  it("stores the margin of a forecast's end in mg/dL too", async () => {
    glucoseUnits.current = "mmol";
    try {
      const leaf: ConditionNode = {
        type: "eventual_glucose",
        eventual_glucose: { operator: "<", value: 72, clear_margin: 18 },
      };
      await render(RuleBuilderLeafEditor, { props: { node: leaf } });

      await page.getByRole("spinbutton", { name: "Clear margin" }).fill("0.5");

      expect(leaf.eventual_glucose?.clear_margin).toBeCloseTo(9, 0);
    } finally {
      glucoseUnits.current = "mg/dl";
    }
  });

  it("shows no margin input for a leaf without one", async () => {
    await render(RuleBuilderLeafEditor, { props: { node: defaultPayload("iob") } });

    await expect.element(page.getByRole("spinbutton", { name: "Value" })).toBeVisible();
    await expect
      .element(page.getByRole("spinbutton", { name: "Clear margin" }))
      .not.toBeInTheDocument();
  });

  it("hides a margin in auto-resolve conditions, which read none", async () => {
    const leaf: ConditionNode = {
      type: "iob",
      iob: { operator: ">", value: 2, clear_margin: 1 },
    };
    await render(RuleBuilderLeafEditor, { props: { node: leaf, purpose: "resolve" } });

    await expect.element(page.getByRole("spinbutton", { name: "Value" })).toBeVisible();
    await expect
      .element(page.getByRole("spinbutton", { name: "Clear margin" }))
      .not.toBeInTheDocument();
  });

  it("hides a margin on an exact-value comparison, which cannot have one", async () => {
    const leaf: ConditionNode = {
      type: "iob",
      iob: { operator: "==", value: 2, clear_margin: 1 },
    };
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect.element(page.getByRole("spinbutton", { name: "Value" })).toBeVisible();
    await expect
      .element(page.getByRole("spinbutton", { name: "Clear margin" }))
      .not.toBeInTheDocument();
  });

  it("does not let a typed negative margin through", async () => {
    const leaf: ConditionNode = {
      type: "cob",
      cob: { operator: "<", value: 10, clear_margin: 2 },
    };
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByRole("spinbutton", { name: "Clear margin" }).fill("-3");
    expect(leaf.cob?.clear_margin).toBe(0);
  });

  it("steps a value and its clear margin alike, in each unit", async () => {
    const cases: [ConditionNode, string, string, string][] = [
      [
        { type: "threshold", threshold: { operator: "<", value: 70, clear_margin: 5 } },
        "Value",
        "1",
        "0.1",
      ],
      [
        { type: "rate_of_change", rate_of_change: { operator: "<=", value: -2, clear_margin: 1 } },
        "Value",
        "0.1",
        "0.01",
      ],
      [{ type: "cob", cob: { operator: "<", value: 10, clear_margin: 2 } }, "Value", "0.1", "0.1"],
      [
        { type: "carbs_required", carbs_required: { operator: ">", value: 10, clear_margin: 2 } },
        "Value",
        "1",
        "1",
      ],
      [
        {
          type: "glucose_change",
          glucose_change: { operator: "<=", value: -30, window_minutes: 15, clear_margin: 5 },
        },
        "Value",
        "1",
        "0.1",
      ],
      [
        {
          type: "glucose_extreme",
          glucose_extreme: {
            of: AlertWindowExtreme.Max,
            operator: ">",
            value: 250,
            window_minutes: 60,
            clear_margin: 10,
          },
        },
        "Value",
        "1",
        "0.1",
      ],
      [
        {
          type: "sensitivity_ratio",
          sensitivity_ratio: { operator: "<", value: 0.9, clear_margin: 0.1 },
        },
        "Value",
        "0.01",
        "0.01",
      ],
    ];
    for (const units of ["mg/dl", "mmol"] as const) {
      glucoseUnits.current = units;
      try {
        for (const [node, label, mgdlStep, mmolStep] of cases) {
          const { unmount } = await render(RuleBuilderLeafEditor, { props: { node } });
          const expected = units === "mmol" ? mmolStep : mgdlStep;
          await expect
            .element(page.getByRole("spinbutton", { name: label }))
            .toHaveAttribute("step", expected);
          await expect
            .element(page.getByRole("spinbutton", { name: "Clear margin" }))
            .toHaveAttribute("step", expected);
          unmount();
        }
      } finally {
        glucoseUnits.current = "mg/dl";
      }
    }
  });

  it("keeps the fraction of a rate margin and rate in mg/dL", async () => {
    glucoseUnits.current = "mg/dl";
    const leaf: ConditionNode = $state({
      type: "rate_of_change",
      rate_of_change: { operator: "<=", value: -2, clear_margin: 1 },
    });
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByRole("spinbutton", { name: "Clear margin" }).fill("0.4");
    expect(leaf.rate_of_change?.clear_margin).toBe(0.4);
    await expect.element(page.getByRole("spinbutton", { name: "Clear margin" })).toHaveValue(0.4);
    await page.getByRole("spinbutton", { name: "Value" }).fill("-1.5");
    expect(leaf.rate_of_change?.value).toBe(-1.5);
    await expect.element(page.getByRole("spinbutton", { name: "Value" })).toHaveValue(-1.5);
  });

  it("keeps the fraction of a rate margin and rate in mmol/L", async () => {
    glucoseUnits.current = "mmol";
    try {
      const leaf: ConditionNode = $state({
        type: "rate_of_change",
        rate_of_change: { operator: ">=", value: 2, clear_margin: 1 },
      });
      await render(RuleBuilderLeafEditor, { props: { node: leaf } });

      await page.getByRole("spinbutton", { name: "Clear margin" }).fill("0.05");
      expect(leaf.rate_of_change?.clear_margin).toBe(0.9);
      await expect
        .element(page.getByRole("spinbutton", { name: "Clear margin" }))
        .toHaveValue(0.05);
      await page.getByRole("spinbutton", { name: "Value" }).fill("0.01");
      expect(leaf.rate_of_change?.value).toBe(0.18);
      await expect.element(page.getByRole("spinbutton", { name: "Value" })).toHaveValue(0.01);
    } finally {
      glucoseUnits.current = "mg/dl";
    }
  });

  it("says how to correct a margin inside “for at least” only to a reader who can change it", async () => {
    const leaf: ConditionNode = {
      type: "threshold",
      threshold: { operator: "<", value: 70, clear_margin: 5 },
    };
    const wrong = () =>
      page.getByText(/A condition inside “for at least” cannot have a clear margin\./);
    const fix = () => page.getByText(/Remove the margin or the “for at least”\./);
    try {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      const { unmount } = await render(RuleBuilderLeafEditor, {
        props: { node: leaf, underSustained: true },
      });
      await expect.element(fix()).toBeVisible();
      unmount();

      pageState.data = { effectivePermissions: ["alerts.read"] };
      await render(RuleBuilderLeafEditor, { props: { node: leaf, underSustained: true } });
      await expect.element(wrong()).toBeVisible();
      expect(fix().elements()).toHaveLength(0);
    } finally {
      pageState.data = {};
    }
  });

  it("says a stored margin inside “for at least” cannot run, and removes it", async () => {
    const leaf: ConditionNode = $state({
      type: "threshold",
      threshold: { operator: "<", value: 70, clear_margin: 5 },
    });
    await render(RuleBuilderLeafEditor, { props: { node: leaf, underSustained: true } });

    await expect
      .element(page.getByRole("spinbutton", { name: "Clear margin" }))
      .not.toBeInTheDocument();
    await expect
      .element(page.getByText("A condition inside “for at least” cannot have a clear margin."))
      .toBeVisible();
    await page.getByRole("button", { name: "Remove the clear margin" }).click();
    expect(leaf.threshold?.clear_margin).toBeUndefined();
    await expect
      .element(page.getByText("A condition inside “for at least” cannot have a clear margin."))
      .not.toBeInTheDocument();
  });
});

describe("RuleBuilderLeafEditor threshold and rate", () => {
  it("compares glucose by any operator the other glucose conditions offer", async () => {
    const leaf = $state<ConditionNode>(defaultPayload("threshold"));
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect.element(page.getByLabelText("Comparison")).toMatchTextContent("less than");
    await page.getByLabelText("Comparison").click();
    await page.getByRole("option", { name: "at least" }).click();
    flushSync();

    expect(leaf.threshold).toEqual({ operator: ">=", value: 70 });
    await expect.element(page.getByLabelText("Comparison")).toMatchTextContent("at least");
  });

  it("edits a fall as a negative rate, with its unit and what the sign means", async () => {
    glucoseUnits.current = "mg/dl";
    const leaf = $state<ConditionNode>(defaultPayload("rate_of_change"));
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect.element(page.getByLabelText("Comparison")).toMatchTextContent("less than");
    await expect.element(page.getByRole("spinbutton", { name: "Value" })).toHaveValue(-3);
    await expect.element(page.getByText("mg/dL per minute").first()).toBeVisible();
    await expect.element(page.getByText("A fall is a negative number.")).toBeVisible();

    await page.getByLabelText("Comparison").click();
    await page.getByRole("option", { name: "at least" }).click();
    await page.getByRole("spinbutton", { name: "Value" }).fill("2");
    flushSync();

    expect(leaf.rate_of_change).toEqual({ operator: ">=", value: 2 });
  });
});

describe("RuleBuilderLeafEditor durations", () => {
  it("shows a stored age in the largest unit that holds it exactly", async () => {
    for (const [minutes, amount, unit] of [
      [14400, 10, "days"],
      [4320, 3, "days"],
      [120, 2, "hours"],
      [90, 90, "minutes"],
    ] as const) {
      const { unmount } = await render(RuleBuilderLeafEditor, {
        props: { node: { type: "site_age", site_age: { operator: ">=", minutes } } },
      });
      await expect.element(page.getByRole("spinbutton", { name: "Duration" })).toHaveValue(amount);
      await expect.element(page.getByLabelText("Unit")).toMatchTextContent(unit);
      unmount();
    }
  });

  it("stores whole minutes for the number and unit typed", async () => {
    const leaf = $state<ConditionNode>({
      type: "sensor_age",
      sensor_age: { operator: ">=", minutes: 14400 },
    });
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByRole("spinbutton", { name: "Duration" }).fill("7");
    expect(leaf.sensor_age?.minutes).toBe(7 * 1440);

    await page.getByLabelText("Unit").click();
    await page.getByRole("option", { name: "hours" }).click();
    flushSync();
    expect(leaf.sensor_age?.minutes).toBe(7 * 60);

    await page.getByRole("spinbutton", { name: "Duration" }).fill("1.5");
    expect(leaf.sensor_age?.minutes).toBe(90);
    await expect.element(page.getByRole("spinbutton", { name: "Duration" })).toHaveValue(1.5);
    await expect.element(page.getByLabelText("Unit")).toMatchTextContent("hours");
  });

  it("stores the hours typed for a tracker's age in minutes", async () => {
    const leaf: ConditionNode = {
      type: "tracker_age",
      tracker_age: { tracker_definition_id: "", operator: ">=", minutes: 1440 },
    };
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect.element(page.getByRole("spinbutton", { name: "Hours" })).toHaveValue(24);
    await page.getByRole("spinbutton", { name: "Hours" }).fill("48");

    expect(leaf.tracker_age?.minutes).toBe(2880);
  });

  it.each(["loop_stale", "loop_enaction_stale"] as const)(
    "shows the stored comparison of %s and offers the others",
    async (kind) => {
      const leaf = $state<ConditionNode>({ type: kind, [kind]: { operator: "<", minutes: 15 } });
      await render(RuleBuilderLeafEditor, { props: { node: leaf } });

      await expect.element(page.getByLabelText("Comparison")).toMatchTextContent("less than");
      expect(leaf[kind]?.operator).toBe("<");
      await page.getByLabelText("Comparison").click();
      await page.getByRole("option", { name: "at most" }).click();
      flushSync();
      expect(leaf[kind]?.operator).toBe("<=");
    }
  );

  it("keeps the unit typed in while the number grows past the next unit", async () => {
    const leaf = $state<ConditionNode>({
      type: "staleness",
      staleness: { operator: ">=", minutes: 60 },
    });
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect.element(page.getByLabelText("Unit")).toMatchTextContent("hours");
    await page.getByRole("spinbutton", { name: "Duration" }).fill("24");

    expect(leaf.staleness?.minutes).toBe(1440);
    await expect.element(page.getByRole("spinbutton", { name: "Duration" })).toHaveValue(24);
    await expect.element(page.getByLabelText("Unit")).toMatchTextContent("hours");
  });

  it("refuses a value that is not a whole number of minutes, and keeps the stored one", async () => {
    const leaf = $state<ConditionNode>({
      type: "staleness",
      staleness: { operator: ">=", minutes: 15 },
    });
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByRole("spinbutton", { name: "Duration" }).fill("2.5");

    expect(leaf.staleness?.minutes).toBe(15);
    await expect
      .element(page.getByRole("spinbutton", { name: "Duration" }))
      .toHaveAttribute("aria-invalid", "true");
    await expect
      .element(page.getByText("Enter a whole number of minutes, 0 or more."))
      .toBeVisible();

    await page.getByRole("spinbutton", { name: "Duration" }).fill("25");
    expect(leaf.staleness?.minutes).toBe(25);
    await expect
      .element(page.getByText("Enter a whole number of minutes, 0 or more."))
      .not.toBeInTheDocument();
  });
});

describe("RuleBuilderLeafEditor sensor state minutes", () => {
  it("offers minutes only when No value is the only state, and says why otherwise", async () => {
    const leaf: ConditionNode = {
      type: "sensor_state",
      sensor_state: { states: [SensorState.Error] },
    };

    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect
      .element(page.getByRole("spinbutton", { name: "Minutes, optional" }))
      .toBeDisabled();
    await expect
      .element(page.getByText("Only for No value. The other states have no start time."))
      .toBeVisible();
  });

  it("lets No value alone take minutes", async () => {
    const leaf: ConditionNode = {
      type: "sensor_state",
      sensor_state: { states: [SensorState.NoValue], for_minutes: 30 },
    };

    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect.element(page.getByRole("spinbutton", { name: "Minutes, optional" })).toBeEnabled();
    await expect
      .element(page.getByRole("spinbutton", { name: "Minutes, optional" }))
      .toHaveValue(30);
    await expect
      .element(page.getByText("Only for No value. The other states have no start time."))
      .not.toBeInTheDocument();
  });

  it("drops the minutes when another state joins No value", async () => {
    const leaf: ConditionNode = {
      type: "sensor_state",
      sensor_state: { states: [SensorState.NoValue], for_minutes: 30 },
    };

    await render(RuleBuilderLeafEditor, { props: { node: leaf } });
    await page.getByRole("button", { name: "Error" }).click();

    expect(leaf.sensor_state?.states).toEqual([SensorState.NoValue, SensorState.Error]);
    expect(leaf.sensor_state?.for_minutes).toBeUndefined();
  });
});

describe("RuleBuilderLeafEditor limit from a fact", () => {
  it("compares with a target in place of a number, and stores no number", async () => {
    const leaf = $state<ConditionNode>({
      type: "threshold",
      threshold: { operator: "<", value: 70 },
    });
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByLabelText("Compare with").click();
    await page.getByRole("option", { name: "Target low" }).click();
    flushSync();

    expect(leaf.threshold?.value_from).toEqual({
      fact: AlertLimitFact.TargetLow,
      offset: undefined,
    });
    expect(leaf.threshold?.value).toBeUndefined();
    await expect.element(page.getByRole("spinbutton", { name: "Offset" })).toBeVisible();
    await expect
      .element(
        page.getByText(
          "If your profile has no target range, this condition does not know if it is true."
        )
      )
      .toBeVisible();
  });

  it("stores a signed offset typed in mmol/L in mg/dL", async () => {
    glucoseUnits.current = "mmol";
    const leaf = $state<ConditionNode>({
      type: "eventual_glucose",
      eventual_glucose: { operator: "<", value_from: { fact: AlertLimitFact.TargetLow } },
    });
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByRole("spinbutton", { name: "Offset" }).fill("-1");

    expect(leaf.eventual_glucose?.value_from?.offset).toBeCloseTo(-18, 0);
    glucoseUnits.current = "mg/dl";
  });

  it("offers the latest glucose to a forecast but not to a threshold", async () => {
    await render(RuleBuilderLeafEditor, {
      props: { node: { type: "threshold", threshold: { operator: "<", value: 70 } } },
    });
    await page.getByLabelText("Compare with").click();

    await expect.element(page.getByRole("option", { name: "Target high" })).toBeVisible();
    expect(page.getByRole("option", { name: "Latest glucose" }).elements()).toHaveLength(0);
  });

  it("goes back to a number and drops the fact", async () => {
    const leaf = $state<ConditionNode>({
      type: "predicted",
      predicted: {
        operator: "<",
        within_minutes: 30,
        value_from: { fact: AlertLimitFact.LatestGlucose, offset: -30 },
      },
    });
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByLabelText("Compare with").click();
    await page.getByRole("option", { name: "Number" }).click();
    flushSync();

    expect(leaf.predicted?.value_from).toBeUndefined();
    expect(leaf.predicted?.value).toBe(70);
  });
});

describe("RuleBuilderLeafEditor forecast curve", () => {
  const forecast = (choice: object = {}): ConditionNode => ({
    type: "predicted",
    predicted: { operator: "<", value: 70, within_minutes: 30, ...choice },
  });

  it("shows no curve choice for a condition that reads the default forecast", async () => {
    await render(RuleBuilderLeafEditor, { props: { node: forecast() } });

    await expect.element(page.getByLabelText("Forecast choice")).not.toBeInTheDocument();
  });

  it("shows the one curve a condition reads, and says what an absent curve does", async () => {
    await render(RuleBuilderLeafEditor, {
      props: { node: forecast({ curve: ForecastCurve.Cob }) },
    });

    await expect.element(page.getByLabelText("Forecast curve")).toMatchTextContent("COB forecast");
    await expect
      .element(
        page.getByText("If the loop does not send this curve, the rule waits and shows the cause.")
      )
      .toBeVisible();
  });

  it.each(["min_of", "max_of"])("says that %s leaves out an absent curve", async (choice) => {
    await render(RuleBuilderLeafEditor, {
      props: { node: forecast({ [choice]: [ForecastCurve.Iob, ForecastCurve.Cob] }) },
    });

    await expect
      .element(
        page.getByText(
          "If the loop does not send one of these curves, the rule uses the others. If it sends none of them, the rule waits and shows the cause."
        )
      )
      .toBeVisible();
  });

  it("keeps at least one curve in a lowest-of list", async () => {
    const leaf = forecast({ min_of: [ForecastCurve.Iob, ForecastCurve.Zt] });
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByRole("button", { name: "UAM forecast" }).click();
    expect(leaf.predicted?.min_of).toEqual([
      ForecastCurve.Iob,
      ForecastCurve.Zt,
      ForecastCurve.Uam,
    ]);

    await page.getByRole("button", { name: "IOB forecast" }).click();
    await page.getByRole("button", { name: "Zero temp forecast" }).click();
    await page.getByRole("button", { name: "UAM forecast" }).click();
    expect(leaf.predicted?.min_of).toEqual([ForecastCurve.Uam]);
  });

  it("edits a highest-of list as a highest-of list", async () => {
    const leaf = $state(forecast({ max_of: [ForecastCurve.Iob] }));
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByRole("button", { name: "COB forecast" }).click();

    await expect.element(page.getByLabelText("Forecast choice")).toMatchTextContent("highest of");
    expect(leaf.predicted?.max_of).toEqual([ForecastCurve.Iob, ForecastCurve.Cob]);
    expect(leaf.predicted?.min_of).toBeUndefined();
  });

  it("edits the eventual glucose in the display unit and stores mg/dL", async () => {
    glucoseUnits.current = "mmol";
    const leaf: ConditionNode = {
      type: "eventual_glucose",
      eventual_glucose: { operator: "<", value: 90 },
    };
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await page.getByRole("spinbutton", { name: "Value" }).fill("4");

    expect(leaf.eventual_glucose?.value).toBeCloseTo(72, 0);
    glucoseUnits.current = "mg/dl";
  });
});

describe("RuleBuilderLeafEditor time window conditions", () => {
  it("edits a fall in the display unit, stores the signed change in mg/dL, and says what the change is", async () => {
    glucoseUnits.current = "mmol";
    try {
      const leaf: ConditionNode = $state({
        type: "glucose_change",
        glucose_change: { operator: "<=", value: -36, window_minutes: 15, clear_margin: 9 },
      });
      await render(RuleBuilderLeafEditor, { props: { node: leaf } });

      await expect.element(page.getByRole("spinbutton", { name: "Value" })).toHaveValue(-2);
      await expect.element(page.getByRole("spinbutton", { name: "Clear margin" })).toHaveValue(0.5);
      await page.getByRole("spinbutton", { name: "Value" }).fill("-1.5");
      expect(leaf.glucose_change?.value).toBe(-27);
      await page.getByRole("spinbutton", { name: "Window minutes" }).fill("20");
      expect(leaf.glucose_change?.window_minutes).toBe(20);
      await expect
        .element(
          page.getByText(
            "The change is the newest reading minus the oldest reading in the window.",
            { exact: false }
          )
        )
        .toBeVisible();
    } finally {
      glucoseUnits.current = "mg/dl";
    }
  });

  it("chooses the lowest or the highest reading of the window", async () => {
    glucoseUnits.current = "mg/dl";
    const leaf: ConditionNode = $state(defaultPayload("glucose_extreme"));
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect.element(page.getByLabelText("Lowest or highest")).toMatchTextContent("Lowest");
    await page.getByLabelText("Lowest or highest").click();
    await page.getByRole("option", { name: "Highest" }).click();
    expect(leaf.glucose_extreme?.of).toBe(AlertWindowExtreme.Max);
    await expect
      .element(page.getByText("The time window ends at the newest reading."))
      .toBeVisible();
  });

  it("compares a number of readings, or a percent, never both", async () => {
    glucoseUnits.current = "mg/dl";
    const leaf: ConditionNode = $state(defaultPayload("glucose_count"));
    await render(RuleBuilderLeafEditor, { props: { node: leaf } });

    await expect
      .element(page.getByRole("spinbutton", { name: "Number of readings" }))
      .toHaveValue(3);
    await page.getByRole("spinbutton", { name: "Reading value" }).fill("60");
    expect(leaf.glucose_count?.reading?.value).toBe(60);

    await page.getByLabelText("Number or percent").click();
    await page.getByRole("option", { name: "Percent" }).click();

    await expect
      .element(page.getByRole("spinbutton", { name: "Percent" }))
      .toHaveAttribute("max", "100");
    await page.getByRole("spinbutton", { name: "Percent" }).fill("25");
    expect(leaf.glucose_count?.percent).toEqual({ operator: ">=", value: 25 });
    expect(leaf.glucose_count?.count).toBeUndefined();
  });

  it("offers no clear margin on a reading count", async () => {
    await render(RuleBuilderLeafEditor, { props: { node: defaultPayload("glucose_count") } });

    await expect.element(page.getByRole("spinbutton", { name: "Window minutes" })).toBeVisible();
    await expect
      .element(page.getByRole("spinbutton", { name: "Clear margin" }))
      .not.toBeInTheDocument();
  });
});

describe("RuleBuilderLeafEditor with the forecast off", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["*"] };
  });
  afterEach(() => {
    pageState.data = {};
    forecast.missingSetting = null;
  });

  const forecastLeaf = (): ConditionNode => ({
    type: "predicted",
    predicted: { operator: "<", value: 70, within_minutes: 30 },
  });

  it("names the missing setting under a forecast condition, with a link to where it is set", async () => {
    forecast.missingSetting = "insulin_action_time";
    await render(RuleBuilderLeafEditor, { props: { node: forecastLeaf() } });

    const note = page.getByTestId("forecast-off");
    await expect.element(note).toMatchTextContent("Forecast off: no insulin action time set.");
    await expect
      .element(
        note.getByRole("link", {
          name: "Set a rapid-acting insulin and its action time in Devices.",
        })
      )
      .toHaveAttribute("href", expect.stringMatching(/\/setup\/devices$/));
  });

  it("shows nothing under a forecast condition while the forecast runs", async () => {
    await render(RuleBuilderLeafEditor, { props: { node: forecastLeaf() } });

    await expect.element(page.getByRole("spinbutton").first()).toBeVisible();
    expect(page.getByTestId("forecast-off").elements()).toHaveLength(0);
  });

  it("shows nothing under a condition that does not use the forecast", async () => {
    forecast.missingSetting = "sensitivity";
    await render(RuleBuilderLeafEditor, { props: { node: defaultPayload("threshold") } });

    await expect.element(page.getByRole("spinbutton").first()).toBeVisible();
    expect(page.getByTestId("forecast-off").elements()).toHaveLength(0);
  });
});
