import { describe, expect, it } from "vitest";
import { planFor, type ChapterId, type Plan, type Selections } from "./plan.js";
import { connections, isFinished, isLeft } from "./progress.js";

const NEW: Selections = {
  start: "new",
  hosting: "hosted",
  sensor: "dexcom-g7",
  pump: "tslim-x2",
  system: "Control-IQ",
  products: ["clock", "member-account"],
};
const idsOf = (plan: Plan, ...chapters: ChapterId[]) =>
  plan.chapters.filter(({ id }) => chapters.includes(id)).flatMap((c) => c.steps.map((s) => s.id));
const at = (plan: Plan, ...chapters: ChapterId[]) => {
  const { ready, connected } = connections(plan, idsOf(plan, ...chapters));
  return { ready: [...ready].sort(), connected: [...connected].sort() };
};

describe("the lines of the picture", () => {
  const plan = planFor(NEW);

  it("are planned, then ready, and connected only after the person saw a reading", () => {
    expect(at(plan)).toEqual({ ready: [], connected: [] });
    expect(at(plan, "get-ready")).toEqual({ ready: ["dexcom"], connected: [] });
    expect(at(plan, "get-ready", "site")).toEqual({
      ready: ["dexcom", "nocturne"],
      connected: [],
    });
    expect(at(plan, "get-ready", "site", "first-reading").connected).toEqual([
      "dexcom",
      "nocturne",
    ]);
  });

  it("reach a school with the step that invites its people", () => {
    const school = planFor({ ...NEW, products: ["school-account"] });
    expect(at(school, "first-reading", "followers").connected).toContain("school-account");
  });

  it("are connected one by one, each with all of its own steps", () => {
    const seen = idsOf(plan, "first-reading");
    const done = idsOf(plan, "followers");
    const clock = done.filter((id) => id.startsWith("clock/"));
    expect(clock).toHaveLength(2);
    const connected = (ids: string[]) => connections(plan, ids).connected.has("clock");
    expect(connected([...seen, ...clock.slice(1)])).toBe(false);
    expect(connected([...seen, ...clock])).toBe(true);
    // Without a reading it has nothing to show.
    expect(connected(clock)).toBe(false);
    expect(connections(plan, clock).ready.has("clock")).toBe(true);
    expect(at(plan, "insulin").connected).toEqual(["tandem"]);
  });

  it("leave the sensor planned while its glucose comes through Nightscout", () => {
    const moving = planFor({ ...NEW, start: "nightscout" });
    const first = at(moving, "get-ready", "site", "first-reading");
    expect(first.connected).toEqual(["nightscout", "nocturne"]);
    expect(at(moving, "glucose").connected).toEqual(["dexcom"]);
  });

  it("connect the meter with the first value", () => {
    const meter = planFor({ ...NEW, sensor: "none", pump: "none" });
    expect(at(meter, "first-reading").connected).toEqual(["meter", "nocturne"]);
  });
});

it("leaves nothing in a part that waits, and an answer in one that asks", () => {
  const chapter = (more: Partial<Selections>, id: ChapterId) =>
    planFor({ start: "new", hosting: "hosted", ...more }).chapters.find((c) => c.id === id)!;
  const waits = chapter({ sensor: "dexcom-one-plus" }, "first-reading");
  expect([isLeft(waits, []), isFinished(waits, [])]).toEqual([false, false]);
  const asks = chapter({}, "get-ready");
  expect([isLeft(asks, []), isFinished(asks, [])]).toEqual([true, false]);
});
