import { describe, expect, it } from "vitest";
import type { PlanProductId } from "#lib/constants/setup-plan.js";
import { connectedSources, nextMark, planParts, type PlanSteps } from "./plan-marks.js";

const NONE: ReadonlySet<string> = new Set();

describe("the sources that are connected", () => {
  it("are the configured connectors and the apps that send here", () => {
    const connected = connectedSources(
      [
        { id: "dexcom", isConfigured: true },
        { id: "glooko", isConfigured: false },
        { id: "tandem" },
      ],
      [{ sourceType: "xDrip" }]
    );

    expect([...connected]).toEqual(["dexcom", "xdrip"]);
  });

  it("have no app whose readings a connector copied", () => {
    expect(
      connectedSources([], [{ sourceType: "loop", connectorId: "nightscout" }]).has("loop")
    ).toBe(false);
  });
});

describe("the parts of a plan", () => {
  const plan: PlanProductId[] = [
    "dexcom",
    "glooko",
    "nightscout",
    "public-link",
    "discord",
    "clock",
  ];

  it("are what is marked, what is connected and what stays with the guide", () => {
    expect(planParts(plan, "core", new Set(["dexcom"]))).toEqual({
      marked: ["glooko", "nightscout", "public-link", "discord"],
      connected: ["dexcom"],
      guide: ["clock"],
    });
  });

  it("leave the move from Nightscout to the guide after the first run, unless it is done", () => {
    expect(planParts(["nightscout"], "hub", NONE).guide).toEqual(["nightscout"]);
    expect(planParts(["nightscout"], "hub", new Set(["nightscout"])).guide).toEqual([]);
  });
});

describe("the next mark of the first run", () => {
  const fresh = (current: number): PlanSteps => ({ current, path: 1, source: 3, migrates: false });
  const moving = (current: number): PlanSteps => ({
    current,
    path: 1,
    source: null,
    migrates: true,
  });

  it.each<[string, PlanProductId[], PlanSteps, ReturnType<typeof nextMark>]>([
    [
      "the path before the sources",
      ["nightscout", "loop"],
      fresh(0),
      { at: "step", step: 1, ids: ["nightscout"] },
    ],
    [
      "the sources in their step",
      ["glooko", "discord"],
      fresh(2),
      { at: "step", step: 3, ids: ["glooko"] },
    ],
    [
      "the setup list for a source after its step",
      ["glooko", "discord"],
      fresh(5),
      { at: "list", ids: ["glooko", "discord"] },
    ],
    [
      "the setup list for an app on the Nightscout path",
      ["nightscout", "loop"],
      moving(3),
      { at: "list", ids: ["loop"] },
    ],
    ["the setup list for sharing", ["guest-link"], fresh(0), { at: "list", ids: ["guest-link"] }],
    [
      "the path step for a person who went on without Nightscout",
      ["nightscout"],
      fresh(2),
      { at: "step", step: 1, ids: ["nightscout"] },
    ],
    ["nothing on the Nightscout path with only Nightscout", ["nightscout"], moving(3), null],
    ["nothing for a plan with no mark left", [], fresh(0), null],
  ])("is %s", (_, ids, steps, next) => {
    expect(nextMark(ids, steps)).toEqual(next);
  });
});
