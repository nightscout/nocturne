import { describe, expect, it } from "vitest";
import type { GoalFact } from "@nocturne/api-client";
import { makeFacts } from "./goal-fixtures.js";
import {
  factKey,
  findMeasures,
  findPresets,
  measureSections,
  presetChoices,
} from "./goal-measures.js";

const placed = (facts: GoalFact[], section: string, group: string, name: string): GoalFact => {
  const listed = facts.find(({ fact }) => fact.field.name === name)!;
  return { ...listed, section, group };
};

const words = (listed: GoalFact) => ({ name: listed.fact.field.label, other: [listed.group] });

describe("the goal editor's measures", () => {
  it("lists the facts by section and group, in the report builder's order", () => {
    const { facts } = makeFacts();
    const steps = placed(facts, "activityBody", "movement", "timeAbove");
    const sections = measureSections(
      [steps, ...facts.filter((f) => f.fact.field.name !== "timeAbove")],
      ["glucose", "activityBody"],
      ["statistics", "ranges", "movement"]
    );

    expect(sections.map((s) => s.id)).toEqual(["glucose", "activityBody"]);
    expect(sections[0].groups.map((g) => g.id)).toEqual(["statistics", "ranges"]);
    expect(sections[0].count).toBe(5);
    expect(sections[0].groups[1].facts.map((f) => f.fact.field.name)).toEqual([
      "timeInRangePercent",
      "timeBelow",
      "timeInOwnRange",
    ]);
    expect(sections[1]).toMatchObject({ count: 1, groups: [{ id: "movement" }] });
  });

  it("lists a section or group the order does not name after the ones it does", () => {
    const { facts } = makeFacts();
    const sections = measureSections(
      [placed(facts, "unknown", "x", "cv"), placed(facts, "glucose", "y", "mean"), facts[0]],
      ["glucose"],
      ["ranges"]
    );
    expect(sections.map((s) => s.id)).toEqual(["glucose", "unknown"]);
    expect(sections[0].groups.map((g) => g.id)).toEqual(["ranges", "y"]);
  });

  it("keys a fact by its dataset and field", () => {
    const [first, second] = makeFacts().facts;
    expect(factKey(first.fact)).not.toBe(factKey(second.fact));
    expect(factKey(first.fact)).toBe(factKey({ ...first.fact }));
  });
});

describe("the goal editor's presets", () => {
  it("offers each preset whose fact the reader was given, and leaves out a set with none", () => {
    const { presets, facts } = makeFacts();
    const onlyCv = facts.filter((f) => f.fact.field.name === "cv");
    const offered = presetChoices(presets, onlyCv);

    expect(offered).toHaveLength(1);
    expect(offered[0].set.id).toBe("consensus-2019");
    expect(offered[0].choices.map((c) => c.preset.field)).toEqual(["cv"]);
    expect(offered[0].choices[0].listed).toBe(onlyCv[0]);
  });

  it("keeps the API's order of the sets", () => {
    const { presets, facts } = makeFacts();
    expect(presetChoices(presets, facts).map(({ set }) => set.id)).toEqual([
      "consensus-2019",
      "consensus-2019-older-or-high-risk",
    ]);
  });
});

describe("finding a measure", () => {
  it("finds the facts whose name or group holds every word, a name that starts with it first", () => {
    const { facts } = makeFacts();
    expect(findMeasures("time below", facts, words).map((f) => f.fact.field.label)).toEqual([
      "Time below consensus range",
    ]);
    expect(findMeasures("range", facts, words).map((f) => f.fact.field.label)).toEqual([
      "Time in consensus range",
      "Time below consensus range",
      "Time above consensus range",
      "Time in own range",
    ]);
    expect(findMeasures("statistics", facts, words).map((f) => f.fact.field.name)).toEqual([
      "cv",
      "mean",
    ]);
    expect(findMeasures("cv", facts, words)[0].fact.field.name).toBe("cv");
  });

  it("finds every fact, in order, for an empty query, and none for a word no fact holds", () => {
    const { facts } = makeFacts();
    expect(findMeasures("  ", facts, words)).toEqual(facts);
    expect(findMeasures("ketones", facts, words)).toEqual([]);
  });

  it("finds presets by the words of the fact each names", () => {
    const { presets, facts } = makeFacts();
    const choices = presetChoices(presets, facts).flatMap(({ choices }) => choices);
    const found = findPresets("time in", choices, (c) => words(c.listed));
    expect(found.map((c) => `${c.set.id}:${c.preset.value}`)).toEqual([
      "consensus-2019:70",
      "consensus-2019-older-or-high-risk:50",
    ]);
  });
});
