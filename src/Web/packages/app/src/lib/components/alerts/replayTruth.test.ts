import { describe, expect, it } from "vitest";
import { TruthLog, assignNodeIds } from "./replayTruth";
import type { ConditionNode } from "./types";

const low: ConditionNode = { type: "threshold", threshold: { operator: "<", value: 70 } };
const high: ConditionNode = { type: "threshold", threshold: { operator: ">", value: 250 } };
const all = (...conditions: ConditionNode[]): ConditionNode => ({
  type: "composite",
  composite: { operator: "and", conditions },
});

describe("assignNodeIds", () => {
  it("counts every condition in pre-order, groups, NOT and “for at least” included", () => {
    const held: ConditionNode = { type: "sustained", sustained: { minutes: 15, child: low } };
    const not: ConditionNode = { type: "not", not: { child: held } };
    const inner = all(high);
    const root = all(not, inner);

    expect([...assignNodeIds(root)]).toEqual([
      [root, 0],
      [not, 1],
      [held, 2],
      [low, 3],
      [inner, 4],
      [high, 5],
    ]);
  });
});

describe("TruthLog", () => {
  const log = new TruthLog({
    R1: [
      { nodeId: 0, points: [{ atMs: 10, value: false, unknown: true }] },
      {
        nodeId: 1,
        points: [
          { atMs: 10, value: true },
          { atMs: 20, value: false },
          { atMs: 30, value: false },
          { atMs: 30, value: true },
        ],
      },
    ],
  });

  it("holds each truth until the next one, the last of two in the same millisecond", () => {
    expect([9, 10, 19, 20, 29, 30, 99].map((at) => log.isTrue("R1", 1, at))).toEqual([
      false,
      true,
      true,
      false,
      false,
      true,
      true,
    ]);
  });

  it("is not true for an unknown truth, another condition or another rule", () => {
    expect(log.isTrue("R1", 0, 50)).toBe(false);
    expect(log.isTrue("R1", 2, 50)).toBe(false);
    expect(log.isTrue("R2", 1, 50)).toBe(false);
  });
});
