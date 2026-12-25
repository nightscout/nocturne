import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, expect, it } from "vitest";
// The portal has no browser suite, so its editor is tested in this one.
import ConditionEditor from "../../../../../portal/src/lib/components/docs/alert-simulator/ConditionEditor.svelte";
import { defaultLeaf } from "../../../../../portal/src/lib/components/docs/alert-simulator/tree";
import type {
  ConditionNode,
  GroupNode,
} from "../../../../../portal/src/lib/components/docs/alert-simulator/wire";

async function editing(condition: ConditionNode, units: "mg/dl" | "mmol" = "mg/dl") {
  const group = $state<GroupNode>({
    type: "composite",
    composite: { operator: "and", conditions: [condition] },
  });
  await render(ConditionEditor, { props: { group, units } });
  return () => $state.snapshot(group.composite.conditions[0]);
}

const held = (): ConditionNode => ({
  type: "sustained",
  sustained: { minutes: 15, child: defaultLeaf("threshold") },
});

const fields: [string, () => ConditionNode, string][] = [
  ["Glucose value", () => defaultLeaf("threshold"), "70"],
  ["Rate", () => defaultLeaf("rate_of_change"), "-3"],
  ["Minutes without a reading", () => defaultLeaf("signal_loss"), "30"],
  ["From", () => defaultLeaf("time_of_day"), "22:00"],
  ["To", () => defaultLeaf("time_of_day"), "06:00"],
  ["Grams", () => defaultLeaf("cob"), "5"],
  ["Units", () => defaultLeaf("iob"), "0.5"],
  ["Minutes since carbs", () => defaultLeaf("time_since_last_carb"), "30"],
  ["Minutes it must hold", held, "15"],
];

const field = (name: string) => page.getByLabelText(name, { exact: true });
const input = (name: string) => field(name).element() as HTMLInputElement;
const text = (name: string) => input(name).value;

describe("the condition editor of the docs simulator", () => {
  it.each(fields)("keeps the stored value of an emptied %s", async (name, condition, shown) => {
    const stored = await editing(condition());

    await field(name).clear();
    expect(text(name)).toBe("");
    expect(stored()).toEqual(condition());

    // Tab goes to the next part of a time field, not out of it.
    input(name).blur();
    await expect.poll(() => text(name)).toBe(shown);
  });

  it.each([
    ["Glucose value", "80", { type: "threshold", threshold: { operator: "<", value: 80 } }],
    ["Rate", "-2.5", { type: "rate_of_change", rate_of_change: { operator: "<=", value: -2.5 } }],
    [
      "Minutes without a reading",
      "45",
      { type: "signal_loss", signal_loss: { timeout_minutes: 45 } },
    ],
    ["From", "21:30", { type: "time_of_day", time_of_day: { from: "21:30", to: "06:00" } }],
    ["To", "07:15", { type: "time_of_day", time_of_day: { from: "22:00", to: "07:15" } }],
    ["Grams", "0", { type: "cob", cob: { operator: ">=", value: 0 } }],
    ["Units", "1.5", { type: "iob", iob: { operator: "<", value: 1.5 } }],
    [
      "Minutes since carbs",
      "20",
      { type: "time_since_last_carb", time_since_last_carb: { operator: "<", minutes: 20 } },
    ],
    [
      "Minutes it must hold",
      "25",
      { type: "sustained", sustained: { minutes: 25, child: defaultLeaf("threshold") } },
    ],
  ])("stores what the person enters in %s", async (name, entered, expected) => {
    const condition = fields.find(([label]) => label === name)![1]();
    const stored = await editing(condition);

    await field(name).fill(entered);

    expect(stored()).toEqual(expected);
  });

  it("stores a glucose entered in mmol/L in mg/dL, and leaves the text as it was typed", async () => {
    const stored = await editing(defaultLeaf("threshold"), "mmol");

    await field("Glucose value").clear();
    await userEvent.type(field("Glucose value"), "4.0");

    expect(text("Glucose value")).toBe("4.0");
    expect(stored()).toMatchObject({ threshold: { value: 72 } });
  });
});
