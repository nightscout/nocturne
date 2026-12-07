import { afterEach, describe, expect, it } from "vitest";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { FactSnapshotLog, leafFactBinding, leafFactText } from "./factSnapshot";
import { summarizeCondition } from "./summarizeCondition.svelte";
import type { ConditionNode } from "./types";

const rateLeaf = (rate: number): ConditionNode => ({
  type: "rate_of_change",
  rate_of_change: { operator: "<=", value: -rate },
});

describe("leafFactBinding rate_of_change", () => {
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it.each(["mg/dl", "mmol"] as const)(
    "shows 1.5 mg/dL per minute as the rule summary does in %s",
    (units) => {
      glucoseUnits.current = units;
      const shown = leafFactBinding(rateLeaf(1.5))!.format(1.5);
      expect(summarizeCondition(rateLeaf(1.5))).toBe(
        `Glucose falling at least ${shown}`
      );
    }
  );

  it("shows the rate in the display unit", () => {
    const format = leafFactBinding(rateLeaf(1.5))!.format;
    glucoseUnits.current = "mg/dl";
    expect(format(1.5)).toBe("1.5 mg/dL per minute");
    glucoseUnits.current = "mmol";
    expect(format(1.5)).toBe("0.08 mmol/L per minute");
  });
});

describe("leafFactText reservoir", () => {
  const leaf: ConditionNode = {
    type: "reservoir",
    reservoir: { operator: "<=", value: 20 },
  };
  const log = (bound: number | undefined) =>
    new FactSnapshotLog({
      reservoir: [{ atMs: 0, value: 18 }],
      reservoir_is_upper_bound:
        bound === undefined ? [] : [{ atMs: 0, value: bound }],
    });

  it("shows an upper bound as at most the estimate", () => {
    expect(leafFactText(leaf, log(1), 10)).toBe("≤ 18 U (estimate)");
  });

  it.each([0, undefined])("shows an exact reservoir plainly when the bound is %s", (bound) => {
    expect(leafFactText(leaf, log(bound), 10)).toBe("18.0 U");
  });

  it("shows nothing before the first reading", () => {
    expect(leafFactText(leaf, log(1), -1)).toBeNull();
  });
});
