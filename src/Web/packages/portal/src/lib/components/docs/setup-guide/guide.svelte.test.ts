import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { hosting } from "#lib/components/docs/hosting/hosting.svelte.js";
import { SetupGuide } from "./guide.svelte.js";
import { rowsOf } from "./picture.svelte.js";
import { copyFragment, readCopy } from "./plan-copy.js";
import type { QuestionId } from "./types.js";

const KEY = "nocturne-docs:setup-guide";
let stored: Map<string, string>;

beforeEach(() => {
  stored = new Map();
  vi.stubGlobal("localStorage", {
    getItem: (key: string) => stored.get(key) ?? null,
    setItem: (key: string, value: string) => void stored.set(key, value),
    removeItem: (key: string) => void stored.delete(key),
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

const started = () => {
  const guide = new SetupGuide();
  guide.start();
  return guide;
};

/** A new person with Dexcom G7 and Omnipod 5, run by Loop. */
function answered() {
  const guide = started();
  const answers: [QuestionId, string[]][] = [
    ["who", ["self"]],
    ["start", ["new"]],
    ["glucose", ["dexcom-g7"]],
    ["phone", ["iphone"]],
    ["app", ["maker-app"]],
    ["insulin", ["pump"]],
    ["pump", ["omnipod-5"]],
    ["runner", ["SmartAdjust"]],
    ["places", ["bed"]],
    ["displays", ["clock"]],
    ["people", ["nobody"]],
    ["more", ["nothing"]],
    ["hosting", ["hosted"]],
  ];
  for (const [id, options] of answers) guide.answer(id, options);
  return guide;
}

const chapter = (guide: SetupGuide, id: string) =>
  guide.plan.chapters.find((other) => other.id === id)!;

function finish(guide: SetupGuide, id: string) {
  for (const step of chapter(guide, id).steps) guide.finish(step);
}

describe("the way through the questions", () => {
  it("asks each question that applies, one after the other, and then shows the plan", () => {
    const guide = started();
    const seen: QuestionId[] = [];
    for (let id: QuestionId | null = "who"; id; id = guide.after(id)) {
      seen.push(id);
      guide.leaveOpen(id);
    }
    expect(seen).toEqual([...guide.questions]);
  });

  it("asks a follow-up question at once", () => {
    const guide = started();
    guide.answer("insulin", ["pump"]);
    expect(guide.after("insulin")).toBe("pump");
    guide.answer("insulin", ["pen"]);
    expect(guide.after("insulin")).toBe("places");
    expect(guide.before("places")).toBe("insulin");
    expect(guide.before("who")).toBeNull();
  });

  it("continues at the first question that has no answer and was not skipped", () => {
    const guide = started();
    guide.answer("who", ["self"]);
    guide.leaveOpen("start");
    expect(guide.firstUnanswered()).toBe("glucose");
  });

  it("counts eight parts, and seven for a person who has a site", () => {
    const guide = started();
    expect(guide.topics).toHaveLength(8);
    guide.answer("start", ["nocturne"]);
    expect(guide.topics).toHaveLength(7);
  });

  it("goes back to the plan after one changed answer, or asks only what is new", () => {
    const guide = answered();
    guide.reachMap();
    guide.answer("glucose", ["dexcom-g6"]);
    expect(guide.after("glucose")).toBeNull();
    // Loop does not run this pump, so what runs it is open again.
    guide.answer("runner", ["loop"]);
    guide.answer("pump", ["tslim-x2"]);
    expect(guide.answered("runner")).toBe(false);
    expect(guide.after("pump")).toBe("runner");
  });
});

describe("a guide from before the question about the app", () => {
  /** What the guide of then saved: no answer about the app. */
  function saveOld(guide: SetupGuide) {
    const { app: _, ...answers } = guide.answers;
    const { open, name, done, aside, mapped } = guide;
    stored.set(
      KEY,
      JSON.stringify({ answers, open, name, done, aside, mapped, savedAt: Date.now() })
    );
  }

  it("keeps its plan and its finished steps, and asks nothing more", () => {
    const guide = answered();
    guide.reachMap();
    finish(guide, "get-ready");
    finish(guide, "site");
    saveOld(guide);

    const again = started();

    expect(again.plan).toEqual(guide.plan);
    expect(again.done).toEqual(guide.done);
    expect(again.selected("app").map(({ id }) => id)).toEqual(["maker-app"]);
    for (const id of again.questions) expect(again.after(id)).toBeNull();
  });

  it("gets the question when it has no plan yet, or when the sensor is new", () => {
    const guide = answered();
    saveOld(guide);
    expect(started().firstUnanswered()).toBe("app");

    guide.answer("glucose", ["meter"]);
    guide.reachMap();
    saveOld(guide);
    const again = started();
    expect(again.answers.app).toBeUndefined();
    again.answer("glucose", ["dexcom-g7"]);
    expect(again.after("glucose")).toBe("app");
  });

  it("does not ask a person who skipped the sensor, until they answer it", () => {
    const guide = answered();
    guide.leaveOpen("glucose");
    guide.reachMap();
    saveOld(guide);
    const again = started();
    expect(again.after("who")).toBeNull();
    again.answer("glucose", ["dexcom-g7"]);
    expect(again.after("glucose")).toBe("app");
  });

  it("keeps the plan of its link", () => {
    const { answers, open, done, aside, plan } = answered();
    const { app: _, ...old } = answers;
    const guide = started();
    guide.adopt({ answers: old, open, done, aside, mapped: true });
    expect(guide.plan).toEqual(plan);
    expect(guide.answers.app).toEqual(["maker-app"]);
  });
});

describe("a person without a phone", () => {
  function without(sensor: string) {
    const guide = answered();
    guide.answer("insulin", ["none"]);
    guide.answer("glucose", [sensor]);
    guide.answer("phone", ["none"]);
    return guide;
  }

  it("gets the answer without an app when they skip the question", () => {
    const guide = without("dexcom-g7");
    expect(guide.answered("app")).toBe(false);
    guide.leaveOpen("app");
    expect(guide.answered("app")).toBe(false);
    expect(guide.open).toEqual(["app"]);
    const { plan } = guide;
    guide.answer("app", ["no-app"]);
    expect(guide.open).toEqual([]);
    expect(plan).toEqual(guide.plan);
  });

  it.each(["dexcom-g7", "guardian-4", "dexcom-one-plus"])(
    "is not told that they said No app when they skipped it for %s, also later and elsewhere",
    (sensor) => {
      const guide = without(sensor);
      guide.leaveOpen("app");
      guide.reachMap();
      finish(guide, "site");
      const linked = started();
      linked.adopt(readCopy(copyFragment(guide))!);
      const skipped = [guide, started(), linked];
      for (const now of skipped) {
        expect(now.asksForApp).toBe(true);
        expect(now.unreadable).toBeUndefined();
        expect(now.picture.sends.some(({ detail }) => detail?.includes("not send"))).toBe(false);
        expect(now.after("who")).toBeNull();
        expect(now.plan).toEqual(guide.plan);
        expect(now.done).toEqual(guide.done);
      }

      guide.answer("app", ["no-app"]);
      linked.adopt(readCopy(copyFragment(guide))!);
      guide.answer("app", ["no-app"]);
      for (const now of [guide, started(), linked]) {
        expect(now.asksForApp).toBe(false);
        expect(now.unreadable).toContain("Do not expect glucose");
      }
    }
  );

  it("is asked when a phone comes after they skipped it", () => {
    const guide = without("dexcom-g7");
    guide.leaveOpen("app");
    guide.reachMap();
    guide.answer("phone", ["iphone"]);
    expect(guide.after("phone")).toBe("app");
    expect(guide.asksForApp).toBe(false);
  });

  it.each([
    ["dexcom-g6", "only from an app on a phone"],
    ["libre3-plus", "only from an app on a phone"],
    ["eversense-365", "only from an app on a phone"],
    ["guardian-4", "Nobody checked yet that Medtronic CareLink"],
    ["simplera-sync", "Nobody checked yet that Medtronic CareLink"],
    ["dexcom-one-plus", "Nobody checked yet that Nocturne"],
  ])("reads what it means for %s, and that values by hand are possible", (sensor, why) => {
    const guide = without(sensor);
    guide.answer("app", ["no-app"]);
    guide.reachMap();
    expect(guide.unreadable).toContain(why);
    expect(guide.unreadable).toContain("Do not expect glucose");
    expect(guide.unreadable).toContain("BG check");
    expect(guide.products).toEqual([]);
    // Each part that has steps can come to its end.
    for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
    expect(guide.complete).toBe(true);
    expect(guide.glucoseShows).toBe(false);
  });

  it("reads the reason for its sensor also beside Nightscout, which keeps the glucose", () => {
    const guide = without("dexcom-g7");
    guide.answer("start", ["nightscout"]);
    guide.answer("app", ["no-app"]);
    guide.reachMap();
    expect(guide.unreadable).toContain("only from an app on a phone");
    expect(guide.unreadable).toContain("only from Nightscout");
    expect(guide.unreadable).not.toContain("Do not expect glucose");
    guide.answer("app", ["maker-app"]);
    expect(guide.unreadable).toBeUndefined();
  });

  it("reads nothing about a missing way when the pump has one, and only the new owner is missing", () => {
    const guide = without("dexcom-g7");
    guide.answer("who", ["helper"]);
    guide.answer("start", ["nightscout"]);
    guide.reachMap();
    expect(guide.asksForApp).toBe(true);
    guide.answer("app", ["no-app"]);
    expect(guide.unreadable).toBeDefined();
    expect(guide.picture.sends.find(({ id }) => id === "sensor")?.detail).toBeTruthy();
    guide.answer("insulin", ["pump"]);
    guide.answer("pump", ["tslim-x2"]);
    guide.answer("runner", ["Control-IQ"]);
    expect(chapter(guide, "glucose").waitsFor).toEqual(["new-owner"]);
    expect(guide.unreadable).toBeUndefined();
    const nodes = rowsOf(guide.picture.sends).map(({ node }) => node);
    expect(nodes.filter(({ detail }) => detail?.includes("not send"))).toEqual([]);
  });

  it("is not asked about the app when each answer gives the same plan", () => {
    const guide = without("dexcom-g7");
    guide.answer("insulin", ["pump"]);
    guide.answer("pump", ["twiist"]);
    guide.answer("glucose", ["libre3-plus"]);
    guide.answer("runner", ["twiist Loop"]);
    guide.reachMap();
    expect(guide.answered("app")).toBe(false);
    expect(guide.asksForApp).toBe(false);
  });

  it("keeps an older plan as it is, and asks", () => {
    const old = without("dexcom-g7");
    old.answer("app", ["maker-app"]);
    old.reachMap();
    const { app: _, ...answers } = old.answers;
    const { open, name, done, aside, mapped } = old;
    stored.set(
      KEY,
      JSON.stringify({ answers, open, name, done, aside, mapped, savedAt: Date.now() })
    );
    const guide = started();
    const linked = started();
    linked.adopt({ answers, open, done, aside, mapped: true });
    for (const now of [guide, linked]) {
      expect(now.plan).toEqual(old.plan);
      expect(now.asksForApp).toBe(true);
      now.answer("app", ["no-app"]);
      expect(now.asksForApp).toBe(false);
    }
    expect(old.asksForApp).toBe(false);
  });
});

it("asks again which app reads another sensor, also after a new visit", () => {
  const guide = answered();
  guide.answer("app", ["zukka"]);
  guide.reachMap();
  const part = guide.plan.chapters.find(({ id }) => id === "get-ready")!;
  finish(guide, "get-ready");
  expect(guide.undoneBy("glucose", ["dexcom-g7"])).toEqual([]);
  expect(guide.undoneBy("glucose", ["libre2"]).map(({ id }) => id)).toEqual([part.id]);
  guide.answer("glucose", ["libre2"]);
  for (const now of [guide, started()]) {
    expect(now.answered("app")).toBe(false);
    expect(now.after("glucose")).toBe("app");
  }
});

it("names each app that has alarms", () => {
  const guide = answered();
  guide.answer("app", ["xdrip4ios"]);
  expect(guide.stepReader.alarms).toEqual(["sensor", "pump", { app: "xDrip4iOS" }]);
});

describe("a new place in a finished plan", () => {
  it("leads to what the person uses there, and a removed one does not", () => {
    const guide = answered();
    guide.reachMap();
    guide.answer("places", ["bed", "home"]);
    expect(guide.after("places")).toBe("displays");
    guide.answer("displays", ["clock", "alexa"]);
    expect(guide.after("displays")).toBeNull();
    guide.answer("places", ["bed"]);
    expect(guide.after("places")).toBeNull();
    // The same places again ask nothing, also when one of them has nothing in it.
    guide.answer("places", ["bed", "phone"]);
    guide.answer("places", ["bed", "phone"]);
    expect(guide.after("places")).toBeNull();
  });
});

describe("the picture of the setup", () => {
  const titles = (guide: SetupGuide) => {
    const { sends, shows } = guide.picture;
    const behind = sends.flatMap((node) => node.behind ?? []);
    return [behind, sends, shows].map((nodes) => nodes.map(({ id }) => id));
  };

  it("starts with an empty place on each side, and grows with each answer", () => {
    const guide = started();
    expect(titles(guide)).toEqual([[], ["empty-in"], ["empty-out"]]);
    guide.answer("start", ["nightscout"]);
    expect(titles(guide)[1]).toEqual(["empty-in", "nightscout"]);
    guide.answer("glucose", ["dexcom-g7"]);
    expect(titles(guide)[1]).toEqual(["sensor", "nightscout"]);
    guide.answer("insulin", ["pump"]);
    guide.answer("pump", ["omnipod-5"]);
    expect(titles(guide)[1]).toEqual(["sensor", "pump", "nightscout"]);
    guide.answer("places", ["phone", "bed"]);
    expect(titles(guide)[2]).toEqual(["place-phone", "place-bed"]);
    guide.answer("displays", ["loopfollow", "clock"]);
    guide.answer("people", ["family", "clinic"]);
    expect(titles(guide)[2]).toEqual(["loopfollow", "clock", "people"]);
    guide.answer("people", ["nobody"]);
    expect(titles(guide)[2]).toEqual(["loopfollow", "clock"]);
  });

  it.each([
    // Loop takes the readings of the app, and nobody knows it for Rockit.
    ["loop", "reader"],
    ["rockit", "sensor"],
  ])("puts the devices behind the app that runs the pump: %s", (app, first) => {
    const guide = answered();
    expect(titles(guide).slice(0, 2)).toEqual([["sensor"], ["reader", "pump"]]);
    guide.answer("runner", [app]);
    expect(titles(guide).slice(0, 2)).toEqual([[first, "pump"], ["app"]]);
  });

  it("says what a person enters", () => {
    const guide = started();
    guide.answer("glucose", ["meter"]);
    guide.answer("insulin", ["pen"]);
    expect(guide.picture.sends.map(({ id, detail }) => [id, detail !== undefined])).toEqual([
      ["sensor", true],
      ["pen", true],
    ]);
  });
});

it("knows what has alarms only when no question about it is open", () => {
  const guide = new SetupGuide();
  guide.answer("glucose", ["dexcom-g7"]);
  expect(guide.stepReader.alarms).toBeUndefined();
  guide.answer("insulin", ["pen"]);
  expect(guide.stepReader.alarms).toEqual(["sensor"]);
  guide.answer("insulin", ["pump"]);
  guide.answer("pump", ["omnipod-5"]);
  expect(guide.stepReader.alarms).toBeUndefined();
  guide.answer("runner", ["loop"]);
  expect(guide.stepReader.alarms).toEqual(["sensor", "pump", { app: "Loop" }]);
  guide.answer("runner", ["SmartAdjust"]);
  expect(guide.stepReader.alarms).toEqual(["sensor", "pump"]);
  guide.answer("glucose", ["meter"]);
  guide.answer("insulin", ["none"]);
  expect(guide.stepReader.alarms).toEqual([]);
});

describe("an answer", () => {
  it("keeps the other answers, also the ones that do not apply for a while", () => {
    const guide = answered();
    guide.answer("insulin", ["pen"]);
    expect(guide.answered("pump")).toBe(false);
    expect(guide.answered("displays")).toBe(true);
    guide.answer("insulin", ["pump"]);
    expect(guide.selected("pump").map(({ id }) => id)).toEqual(["omnipod-5"]);
    expect(guide.selected("runner").map(({ id }) => id)).toEqual(["SmartAdjust"]);
  });

  it("closes a question that was left open, and opens again without one", () => {
    const guide = started();
    guide.leaveOpen("glucose");
    expect(guide.open).toEqual(["glucose"]);
    guide.answer("glucose", ["dexcom-g7"]);
    expect(guide.open).toEqual([]);
    guide.leaveOpen("glucose");
    expect(guide.answered("glucose")).toBe(false);
  });

  it("about the hosting also shows the same path in the other docs", () => {
    const guide = started();
    guide.answer("hosting", ["self-hosted"]);
    expect(hosting.current).toBe("self-host");
    guide.answer("hosting", ["hosted"]);
    expect(hosting.current).toBe("managed");
  });
});

describe("a finished step", () => {
  it("belongs to its product: another product has its own, and changing back restores it", () => {
    const guide = answered();
    finish(guide, "get-ready");
    expect(guide.finished(chapter(guide, "get-ready"))).toBe(true);

    guide.answer("glucose", ["libre3-plus"]);
    expect(guide.finished(chapter(guide, "get-ready"))).toBe(false);

    guide.answer("glucose", ["dexcom-g7"]);
    expect(guide.finished(chapter(guide, "get-ready"))).toBe(true);
  });

  it("finishes its part only with all the others, and a part that waits is not finished", () => {
    const guide = answered();
    const { steps } = chapter(guide, "site");
    for (const step of steps.slice(1)) guide.finish(step);
    expect(guide.finished(chapter(guide, "site"))).toBe(false);
    guide.finish(steps[0]);
    guide.finish(steps[0]);
    expect(guide.finished(chapter(guide, "site"))).toBe(true);
    expect(guide.done).toHaveLength(steps.length);

    const empty = started();
    empty.leaveOpen("glucose");
    expect(chapter(empty, "first-reading").steps).toEqual([]);
    expect(empty.finished(chapter(empty, "first-reading"))).toBe(false);
  });
});

describe("a changed answer that is not saved yet", () => {
  it("names the finished parts that it opens again, and changes nothing", () => {
    const guide = answered();
    finish(guide, "get-ready");
    finish(guide, "alerts");
    const before = JSON.stringify([guide.answers, guide.done, guide.plan]);

    const undone = guide.undoneBy("glucose", ["libre3-plus"]);

    expect(undone.map(({ id }) => id)).toEqual(["get-ready"]);
    expect(JSON.stringify([guide.answers, guide.done, guide.plan])).toBe(before);
  });

  it("names nothing for the same answer, or for a part that stays finished", () => {
    const guide = answered();
    finish(guide, "get-ready");
    expect(guide.undoneBy("glucose", ["dexcom-g7"])).toEqual([]);
    expect(guide.undoneBy("displays", ["sugarpixel"])).toEqual([]);
  });

  it("names a part that leaves the plan", () => {
    const guide = answered();
    finish(guide, "followers");
    expect(guide.undoneBy("displays", []).map(({ id }) => id)).toEqual(["followers"]);
  });
});

describe("the storage of the browser", () => {
  it("brings the whole guide back", () => {
    const guide = answered();
    guide.answer("who", ["caregiver"]);
    guide.call("Sam");
    guide.leaveOpen("people");
    guide.reachMap();
    finish(guide, "get-ready");

    const again = started();

    for (const key of ["answers", "open", "name", "done", "mapped"] as const) {
      expect(again[key]).toEqual(guide[key]);
    }
    expect(again.plan).toEqual(guide.plan);
  });

  it("keeps the plan of a person with a very long name", () => {
    const guide = answered();
    guide.call("Sam ".repeat(30));
    expect(started().answered("glucose")).toBe(true);
    expect(started().name).toBe(guide.name);
  });

  it.each([
    ["no JSON", "{"],
    ["another shape", '{"answers":[]}'],
  ])("is ignored with %s", (_, value) => {
    stored.set(KEY, value);
    const guide = started();
    expect(guide.started).toBe(true);
    expect(guide.begun).toBe(false);
  });

  it("of an older guide keeps what is still here", () => {
    const guide = answered();
    finish(guide, "get-ready");
    const saved = JSON.parse(stored.get(KEY)!);
    stored.set(
      KEY,
      JSON.stringify({ ...saved, answers: { ...saved.answers, shoes: ["big"] }, open: ["shoes"] })
    );
    const again = started();
    expect(again.answers).toEqual(guide.answers);
    expect(again.open).toEqual([]);
    expect(again.done).toEqual(guide.done);
  });

  it("follows another tab, so that an old one brings nothing back", () => {
    const [first, second] = [answered(), started()];
    finish(first, "get-ready");
    second.sync({ key: KEY, newValue: stored.get(KEY)! });
    expect(second.done).toEqual(first.done);

    second.sync({ key: "something-else", newValue: null });
    expect(second.begun).toBe(true);

    first.call("Sam");
    first.clear();
    second.sync({ key: KEY, newValue: null });
    second.answer("who", ["self"]);
    expect(stored.get(KEY)).not.toContain("Sam");
    expect(second.answers).toEqual({ who: ["self"] });
  });

  it("is forgotten after 90 days without a visit", () => {
    vi.useFakeTimers({ now: new Date("2027-01-01T00:00:00Z") });
    answered();
    vi.setSystemTime(new Date("2027-03-31T00:00:00Z"));
    expect(started().begun).toBe(true);
    // That visit was a use, so the 90 days start again.
    vi.setSystemTime(new Date("2027-06-28T00:00:00Z"));
    expect(started().begun).toBe(true);
    vi.setSystemTime(new Date("2027-09-27T00:00:00Z"));
    expect(started().begun).toBe(false);
    expect(stored.has(KEY)).toBe(false);
  });

  it("can be blocked, and the guide works for this visit", () => {
    const refuse = () => {
      throw new DOMException("blocked", "SecurityError");
    };
    vi.stubGlobal("localStorage", { getItem: refuse, setItem: refuse, removeItem: refuse });
    const guide = answered();
    expect(guide.answered("glucose")).toBe(true);
    guide.clear();
    expect(guide.begun).toBe(false);
  });

  it("holds nothing of the guide after the person clears the plan", () => {
    const guide = answered();
    guide.call("Sam");
    docsSite.set("sam.example.com");
    guide.reachMap();
    finish(guide, "get-ready");

    guide.clear();

    expect([...stored.keys()].filter((key) => key !== "nocturne-docs:hosting")).toEqual([]);
    expect(docsSite.host).toBeNull();
    expect(guide.name).toBe("");
    expect(guide.done).toEqual([]);
    expect(guide.mapped).toBe(false);
    expect(started().begun).toBe(false);
  });
});
