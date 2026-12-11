import { describe, expect, it } from "vitest";
import { FlagFactGlucose, GoalComparison } from "@nocturne/api-client";
import { GoalNextStepRequestSchema, GoalRequestSchema } from "@nocturne/api-client/schemas";
import { makeFacts, makeGoal } from "./goal-fixtures.js";
import {
  GOAL_DAYS,
  dayChoices,
  draftOfFact,
  draftOfNextStep,
  draftOfPreset,
  entersTenths,
  fieldErrorsOf,
  findGoalFact,
  fromDisplayValue,
  isComplete,
  measureOfFact,
  missingScopeOf,
  requestOf,
  storedValue,
  termsOf,
  toDisplayValue,
} from "./goal-editor.js";

const catalogue = makeFacts();
const [timeInRange, , , , mean, ownRange] = catalogue.facts.map((listed) => listed.fact);

/** A rejection as a generated command throws it for a 400 with the API's per-field messages. */
const refused = (fields: Record<string, string[]>) => ({
  status: 400,
  body: { message: "Request rejected", fields },
});

describe("a goal's value in the reader's unit", () => {
  it("shows glucose in the reader's unit and sends it in mg/dL", () => {
    expect(toDisplayValue(150, FlagFactGlucose.Level, "mg/dl")).toBe(150);
    expect(toDisplayValue(150, FlagFactGlucose.Level, "mmol")).toBe(8.3);
    expect(fromDisplayValue(8.3, FlagFactGlucose.Level, "mmol")).toBe(150);
    expect(fromDisplayValue(150, FlagFactGlucose.Level, "mg/dl")).toBe(150);
  });

  it("leaves a value that is not glucose in its own unit", () => {
    expect(toDisplayValue(2.5, FlagFactGlucose.None, "mmol")).toBe(2.5);
    expect(fromDisplayValue(2.5, FlagFactGlucose.None, "mmol")).toBe(2.5);
    expect(fromDisplayValue(36, undefined, "mmol")).toBe(36);
  });

  it("takes one decimal place only for glucose a reader enters in mmol/L", () => {
    expect(entersTenths(FlagFactGlucose.Level, "mmol")).toBe(true);
    expect(entersTenths(FlagFactGlucose.Level, "mg/dl")).toBe(false);
    expect(entersTenths(FlagFactGlucose.None, "mmol")).toBe(false);
  });

  it("round-trips a mmol/L reader's next step of a mean glucose goal to mg/dL", () => {
    const goal = makeGoal({
      field: "mean",
      label: "Mean glucose",
      unit: "mg/dL",
      glucose: FlagFactGlucose.Level,
      comparison: GoalComparison.AtMost,
      value: 153,
    });

    const draft = draftOfNextStep(goal, "mmol");
    expect(draft.value).toBe(8.5);
    expect(storedValue(draft, "mmol")).toBe(153);

    draft.value = 8;
    expect(isComplete(draft) && termsOf(draft, "mmol").value).toBe(144);
    expect(toDisplayValue(144, FlagFactGlucose.Level, "mmol")).toBe(8);
  });

  it("sends a glucose value the reader did not change as the API stores it, not converted there and back", () => {
    const goal = makeGoal({
      field: "mean",
      label: "Mean glucose",
      unit: "mg/dL",
      glucose: FlagFactGlucose.Level,
      comparison: GoalComparison.AtMost,
      value: 161,
    });

    const draft = draftOfNextStep(goal, "mmol");

    expect(draft.value).toBe(8.9);
    expect(draft.opened).toEqual({ stored: 161, shown: 8.9 });
    expect(
      fromDisplayValue(8.9, FlagFactGlucose.Level, "mmol"),
      "the value converted back is another"
    ).toBe(160);
    expect(storedValue(draft, "mmol")).toBe(161);
    expect(isComplete(draft) && termsOf(draft, "mmol").value).toBe(161);

    draft.value = 9;
    expect(storedValue(draft, "mmol")).toBe(162);
    expect(isComplete(draft) && termsOf(draft, "mmol").value).toBe(162);
    draft.value = 8.9;
    expect(storedValue(draft, "mmol"), "the value it opened with, entered again").toBe(161);
  });

  it("keeps the decimal places of a glucose value for a reader in mg/dL", () => {
    const goal = makeGoal({
      field: "sd",
      label: "SD",
      unit: "mg/dL",
      glucose: FlagFactGlucose.Level,
      comparison: GoalComparison.AtMost,
      value: 40.5,
    });

    const draft = draftOfNextStep(goal, "mg/dl");

    expect(draft.value).toBe(40.5);
    expect(draft.opened).toBeUndefined();
    expect(isComplete(draft) && termsOf(draft, "mg/dl").value).toBe(40.5);
    expect(toDisplayValue(40.5, FlagFactGlucose.Level, "mg/dl")).toBe(40.5);
    expect(fromDisplayValue(40.5, FlagFactGlucose.Level, "mg/dl")).toBe(40.5);
  });

  it("opens a glucose preset for a mmol/L reader on the preset's own value", () => {
    const preset = {
      dataset: "glucose_statistics",
      field: "mean",
      days: 14,
      comparison: GoalComparison.AtMost,
      value: 154,
    };

    const draft = draftOfPreset(preset, mean, "mmol");

    expect(draft.value).toBe(8.5);
    expect(isComplete(draft) && requestOf(draft, "mmol").value).toBe(154);
  });
});

describe("a goal draft", () => {
  it("starts a preset on its own days, comparison and value, with no due date", () => {
    expect(draftOfPreset(catalogue.presets[0].goals[0], timeInRange, "mmol")).toEqual({
      measure: {
        dataset: "glucose_statistics",
        field: "timeInRangePercent",
        label: "Time in consensus range",
        unit: "%",
        glucose: FlagFactGlucose.None,
      },
      comparison: GoalComparison.AtLeast,
      value: 70,
      days: 14,
      dueOn: "",
    });
  });

  it("starts a fact from the full list on 14 days with no value, so it is not complete", () => {
    const draft = draftOfFact(mean);

    expect(draft.measure).toEqual(measureOfFact(mean));
    expect(draft.days).toBe(14);
    expect(draft.value).toBeNull();
    expect(isComplete(draft)).toBe(false);
    expect(storedValue(draft, "mg/dl")).toBeNull();
    expect(isComplete({ ...draft, value: Number.NaN })).toBe(false);
  });

  it("starts a next step on the terms of the goal it follows, and names that goal", () => {
    const goal = makeGoal({ days: 30, dueOn: "2027-03-01" });

    expect(draftOfNextStep(goal, "mg/dl")).toEqual({
      measure: {
        dataset: goal.dataset,
        field: goal.field,
        label: goal.label,
        unit: "%",
        glucose: FlagFactGlucose.None,
      },
      comparison: GoalComparison.AtLeast,
      value: 60,
      days: 30,
      dueOn: "",
      followsId: goal.id,
    });
  });

  it("offers 7, 14, 30 and 90 days, and the days of a goal a step follows when they are others", () => {
    expect(GOAL_DAYS).toEqual([7, 14, 30, 90]);
    expect(dayChoices(14)).toEqual([7, 14, 30, 90]);
    expect(dayChoices(21)).toEqual([7, 14, 21, 30, 90]);
  });

  it("sends a new goal as the API takes it, with a due date only when one is given", () => {
    const draft = { ...draftOfFact(mean), comparison: GoalComparison.AtMost, value: 8.3, days: 30 };
    if (!isComplete(draft)) throw new Error("the draft has a value");

    const request = requestOf(draft, "mmol");
    const dated = requestOf({ ...draft, dueOn: "2027-03-01" }, "mmol");

    expect(request).toEqual({
      dataset: "glucose_statistics",
      field: "mean",
      days: 30,
      comparison: GoalComparison.AtMost,
      value: 150,
      dueOn: undefined,
    });
    expect(dated.dueOn).toBe("2027-03-01");
    expect(GoalRequestSchema.safeParse(request).success).toBe(true);
    expect(GoalRequestSchema.safeParse(dated).success).toBe(true);
    expect(GoalNextStepRequestSchema.safeParse(termsOf(draft, "mmol")).success).toBe(true);
  });
});

describe("which facts a reader can write a goal on", () => {
  it("finds a fact by its dataset and field", () => {
    expect(findGoalFact(catalogue.facts, "glucose_statistics", "mean")?.fact).toBe(mean);
    expect(findGoalFact(catalogue.facts, "glucose_statistics", "removed")).toBeUndefined();
  });

  it("names the scope the reader lacks for a fact the API does not permit", () => {
    expect(missingScopeOf(timeInRange, ["glucose.read", "reports.read"])).toBeNull();
    expect(missingScopeOf(ownRange, ["glucose.read", "reports.read"])).toBe("therapy.read");
    expect(missingScopeOf(ownRange, ["glucose.readwrite", "reports.read"])).toBe("therapy.read");
  });

  it("still names a scope when the reader's scopes do not show which is missing", () => {
    expect(missingScopeOf(ownRange, ["*"])).toBe("glucose.read");
    expect(missingScopeOf({ ...ownRange, scopes: [] }, [])).toBe("");
  });
});

describe("the API's messages for a refused goal", () => {
  it("puts each message at the part of the form its field belongs to", () => {
    expect(
      fieldErrorsOf(
        refused({
          value: ["Send a value of Time in consensus range from 0 to 100."],
          Days: ["Send the last N days as a whole number, 1 to 90."],
          field: ["CV is a value as it is now."],
          dataset: ["Send a dataset."],
          "$.dueOn": ["Send a date."],
          Comparison: ["Send a comparison: at least or at most."],
          tenant: ["Another message."],
        })
      )
    ).toEqual({
      measure: ["CV is a value as it is now.", "Send a dataset."],
      comparison: ["Send a comparison: at least or at most."],
      value: ["Send a value of Time in consensus range from 0 to 100."],
      days: ["Send the last N days as a whole number, 1 to 90."],
      dueOn: ["Send a date."],
      other: ["Another message."],
    });
  });

  it("is null for a refusal that names no field", () => {
    expect(
      fieldErrorsOf({ status: 409, body: { message: "In force", code: "goal_active_for_fact" } })
    ).toBeNull();
    expect(fieldErrorsOf(new Error("offline"))).toBeNull();
  });
});
