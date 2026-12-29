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
  const fresh = (current: number, configuring: string | null = null): PlanSteps => ({
    current,
    path: 1,
    connect: null,
    source: 3,
    configuring,
  });
  const moving = (current: number): PlanSteps => ({
    current,
    path: 1,
    connect: 2,
    source: null,
    configuring: null,
  });
  const step = (index: number, ...ids: PlanProductId[]) => ({ at: "step", step: index, ids });
  const list = (...ids: PlanProductId[]) => ({ at: "list", ids });

  it.each<[string, PlanProductId[], PlanSteps, unknown]>([
    ["the path before the sources", ["nightscout", "loop"], fresh(0), step(1, "nightscout")],
    ["the sources until their step", ["glooko", "discord"], fresh(3), step(3, "glooko")],
    [
      "the source whose own step is open",
      ["dexcom", "glooko"],
      fresh(4, "dexcom"),
      step(4, "dexcom"),
    ],
    [
      "the list, while a source of no plan has its step",
      ["glooko"],
      fresh(4, "tandem"),
      list("glooko"),
    ],
    ["the list after the source steps", ["glooko", "discord"], fresh(5), list("glooko", "discord")],
    [
      "the path step while the Nightscout path is only selected",
      ["nightscout"],
      moving(1),
      step(1, "nightscout"),
    ],
    ["the step that connects Nightscout", ["nightscout", "loop"], moving(2), step(2, "nightscout")],
    ["the list for an app once Nightscout is connected", ["loop"], moving(3), list("loop")],
    [
      "the step to go back to when Nightscout was skipped",
      ["nightscout"],
      moving(5),
      step(2, "nightscout"),
    ],
    ["the list for sharing", ["guest-link"], fresh(0), list("guest-link")],
    [
      "the path step for a person who went on without Nightscout",
      ["nightscout"],
      fresh(2),
      step(1, "nightscout"),
    ],
    ["nothing for a plan with no mark left", [], fresh(0), null],
  ])("is %s", (_, ids, steps, next) => {
    expect(nextMark(ids, steps)).toEqual(next);
  });
});
