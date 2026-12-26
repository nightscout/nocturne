import { flushSync, mount, unmount } from "svelte";
import { afterEach, describe, expect, it } from "vitest";
import ConditionEditor from "./ConditionEditor.svelte";
import { defaultLeaf } from "./tree";
import type { ConditionNode, GroupNode } from "./wire";

let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
});

/** Mounts the editor over one condition, and gives a reader of what it stores. */
function editing(condition: ConditionNode, units: "mg/dl" | "mmol" = "mg/dl") {
  const group = $state<GroupNode>({
    type: "composite",
    composite: { operator: "and", conditions: [condition] },
  });
  mounted = mount(ConditionEditor, { target: document.body, props: { group, units } });
  flushSync();
  return () => $state.snapshot(group.composite.conditions[0]);
}

function field(name: string): HTMLInputElement {
  const input = document.querySelector<HTMLInputElement>(`input[aria-label="${name}"]`);
  if (!input) throw new Error(`No field "${name}"`);
  return input;
}

function enter(name: string, text: string): void {
  field(name).value = text;
  field(name).dispatchEvent(new Event("input", { bubbles: true }));
  flushSync();
}

function leave(name: string): void {
  field(name).dispatchEvent(new Event("blur"));
  flushSync();
}

const held = (minutes: number): ConditionNode => ({
  type: "sustained",
  sustained: { minutes, child: defaultLeaf("threshold") },
});

const FIELDS: [string, ConditionNode, string, string, ConditionNode][] = [
  [
    "Glucose value",
    defaultLeaf("threshold"),
    "70",
    "80",
    { type: "threshold", threshold: { operator: "<", value: 80 } },
  ],
  [
    "Rate",
    defaultLeaf("rate_of_change"),
    "-3",
    "-2.5",
    { type: "rate_of_change", rate_of_change: { operator: "<=", value: -2.5 } },
  ],
  [
    "Minutes without a reading",
    defaultLeaf("signal_loss"),
    "30",
    "45",
    { type: "signal_loss", signal_loss: { timeout_minutes: 45 } },
  ],
  [
    "From",
    defaultLeaf("time_of_day"),
    "22:00",
    "21:30",
    { type: "time_of_day", time_of_day: { from: "21:30", to: "06:00" } },
  ],
  [
    "To",
    defaultLeaf("time_of_day"),
    "06:00",
    "07:15",
    { type: "time_of_day", time_of_day: { from: "22:00", to: "07:15" } },
  ],
  ["Grams", defaultLeaf("cob"), "5", "0", { type: "cob", cob: { operator: ">=", value: 0 } }],
  ["Units", defaultLeaf("iob"), "0.5", "1.5", { type: "iob", iob: { operator: "<", value: 1.5 } }],
  [
    "Minutes since carbs",
    defaultLeaf("time_since_last_carb"),
    "30",
    "20",
    { type: "time_since_last_carb", time_since_last_carb: { operator: "<", minutes: 20 } },
  ],
  ["Minutes it must hold", held(15), "15", "25", held(25)],
];

describe("the condition editor of the docs simulator", () => {
  it.each(FIELDS)("keeps the stored value of an emptied %s", (name, condition, shown) => {
    const stored = editing(structuredClone(condition));

    enter(name, "");
    expect(field(name).value).toBe("");
    expect(stored()).toEqual(condition);

    leave(name);
    expect(field(name).value).toBe(shown);
  });

  it.each(FIELDS)("stores what is entered in %s", (name, condition, _shown, entered, expected) => {
    const stored = editing(structuredClone(condition));

    enter(name, entered);

    expect(stored()).toEqual(expected);
  });

  it("stores a glucose entered in mmol/L in mg/dL, and leaves the text as it was typed", () => {
    const stored = editing(defaultLeaf("threshold"), "mmol");

    enter("Glucose value", "4.0");

    expect(field("Glucose value").value).toBe("4.0");
    expect(stored()).toMatchObject({ threshold: { value: 72 } });
  });
});
