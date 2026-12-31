import { UPLOADER_SOURCES } from "@nocturne/api-client/data-sources";
import { describe, expect, it } from "vitest";
import type { PlanProductId } from "#lib/constants/setup-plan.js";
import {
  connectedSources,
  nextMark,
  planParts,
  type PlanState,
  type PlanSteps,
} from "./plan-marks.js";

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
  const core = (connected: ReadonlySet<string> = NONE): PlanState => ({ stage: "core", connected });

  it("are what is marked, what is connected and what stays with the guide", () => {
    const plan: PlanProductId[] = ["dexcom", "glooko", "nightscout", "public-link", "clock"];
    expect(planParts(plan, core(new Set(["dexcom"])))).toEqual({
      marked: ["glooko", "nightscout", "public-link"],
      connected: ["dexcom"],
      covered: [],
      move: [],
      closed: [],
      guide: ["clock"],
    });
  });

  it("leave the move from Nightscout to the guide after the first run, unless it is done", () => {
    const hub = (connected: ReadonlySet<string>): PlanState => ({ stage: "hub", connected });
    expect(planParts(["nightscout"], hub(NONE)).guide).toEqual(["nightscout"]);
    expect(planParts(["nightscout"], hub(new Set(["nightscout"]))).guide).toEqual([]);
  });

  it("put a planned row that is not open apart", () => {
    const parts = planParts(["guest-link", "email"], {
      stage: "hub",
      connected: NONE,
      closed: new Set(["audience"]),
    });
    expect(parts).toMatchObject({ marked: ["email"], closed: ["guest-link"] });
  });

  describe("for a person with Nightscout", () => {
    it.each<[string, PlanProductId[], PlanState]>([
      ["is connected", ["loop", "tandem", "prelude"], core(new Set(["nightscout"]))],
      ["is in the plan", ["nightscout", "loop", "tandem", "prelude"], core()],
      ["is on the path", ["loop", "tandem", "prelude"], { ...core(), nightscout: true }],
    ])("move an app that sends to it, and no other source, when it %s", (_, plan, state) => {
      const parts = planParts(plan, state);
      expect(parts.move).toEqual(["loop"]);
      expect(parts.marked).toContain("prelude");
      expect(parts.marked).not.toContain("loop");
    });

    it("move each app that reads a sensor", () => {
      const apps = UPLOADER_SOURCES.filter(({ category }) => category === "Cgm").map((a) => a.id);
      expect(apps).toContain("zukka");
      for (const app of apps) {
        expect(planParts([app], core(new Set(["nightscout"]))).move).toEqual([app]);
        expect(planParts([app], core()).marked).toEqual([app]);
      }
    });

    it("keep an account that Nocturne reads beside it", () => {
      const parts = planParts(["glooko", "xdrip"], core(new Set(["nightscout"])));
      expect(parts).toMatchObject({ marked: ["glooko"], move: ["xdrip"] });
    });

    it("do not move an app that already sends here", () => {
      expect(planParts(["loop"], core(new Set(["nightscout", "loop"]))).move).toEqual([]);
    });
  });

  it("mark an app for a person without Nightscout", () => {
    expect(planParts(["loop"], core())).toMatchObject({ marked: ["loop"], move: [] });
  });

  it.each<[string, PlanProductId[], PlanProductId[], [PlanProductId, PlanProductId][]]>([
    ["an account that a loop app covers", ["dexcom", "loop"], ["loop"], [["dexcom", "loop"]]],
    ["a pump account too", ["glooko", "aaps"], ["aaps"], [["glooko", "aaps"]]],
    ["insulin that a sensor app does not send", ["tandem", "xdrip"], ["tandem", "xdrip"], []],
    [
      "food, which a loop app does not bring",
      ["myfitnesspal", "loop"],
      ["myfitnesspal", "loop"],
      [],
    ],
    ["an app that sends no glucose", ["dexcom", "prelude"], ["dexcom", "prelude"], []],
    ["two accounts", ["dexcom", "glooko"], ["dexcom", "glooko"], []],
    ["the history of a service that ends", ["mylife", "loop"], ["mylife", "loop"], []],
  ])("take the rules of the guide for %s", (_, plan, marked, covered) => {
    const parts = planParts(plan, core());
    expect(parts.marked).toEqual(marked);
    expect(parts.covered.map(({ id, by }) => [id, by])).toEqual(covered);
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
