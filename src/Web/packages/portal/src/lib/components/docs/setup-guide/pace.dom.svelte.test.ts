import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page } from "$app/state";
import {
  GUIDE_ROUTES,
  TIME_RANGES,
  allowedProps,
  counts,
  setCounts,
  trackPageview,
} from "#lib/analytics.js";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { close, press, show, text } from "#lib/test-stubs/guide-screen.js";
import CountNote from "./CountNote.svelte";
import DeviceScreen from "./DeviceScreen.svelte";
import { guide, SetupGuide } from "./guide.svelte.js";
import { copyFragment, readCopy } from "./plan-copy.js";
import PlanMap from "./PlanMap.svelte";
import { rangeOf } from "./pace.js";
import { PRODUCTS } from "./products.js";
import GuidePage from "./SetupGuide.svelte";
import StepScreen from "./StepScreen.svelte";
import type { ChapterId } from "./plan.js";
import type { Answers, QuestionId } from "./types.js";

// Only a deployed site counts.
vi.mock("#lib/config.js", async (load) => ({
  ...(await load<typeof import("#lib/config.js")>()),
  PLAUSIBLE_DOMAIN: "docs.example.com",
}));

const TIMES = "nocturne-docs:setup-guide-times";
const NEW: Answers = {
  who: ["caregiver"],
  start: ["new"],
  glucose: ["dexcom-g7"],
  insulin: ["pump"],
  pump: ["omnipod-5"],
  runner: ["SmartAdjust"],
  places: ["bed"],
  displays: ["clock", "sugarpixel"],
  people: ["family"],
  more: ["nothing"],
  hosting: ["hosted"],
};
const MINUTE = 60_000;

type Sent = [event: string, options: { u: string; props: Record<string, string> }];
let sent: Sent[];

function plan(answers: Answers) {
  for (const [id, options] of Object.entries(answers)) guide.answer(id as QuestionId, options);
  guide.reachMap();
}
const chapter = (id: ChapterId) => guide.plan.chapters.find((other) => other.id === id)!;
const openStep = (id: string, stuck = false) => show(StepScreen, { place: guide.find(id)!, stuck });
const events = (name: string) => sent.filter(([event]) => event === name).map(([, o]) => o.props);

beforeEach(() => {
  vi.useFakeTimers({ now: new Date("2027-01-01T00:00:00Z") });
  setCounts(true);
  guide.clear();
  sent = [];
  window.plausible = (event, options) => void sent.push([event, options as Sent[1]]);
});
afterEach(() => {
  close();
  delete window.plausible;
  vi.useRealTimers();
  window.history.replaceState(null, "", "/");
});

it("counts a plan, its parts and the first glucose one time each, with ranges of time", async () => {
  plan(NEW);
  guide.reachMap();
  expect(events("Guide Plan")).toEqual([{ route: "new-hosted" }]);

  const [ready] = chapter("get-ready").steps;
  openStep(ready.id);
  openStep(ready.id);
  await vi.advanceTimersByTimeAsync(2 * 60 * MINUTE);
  await press("I see this");
  expect(events("Guide Chapter Start")).toEqual([{ chapter: "get-ready", route: "new-hosted" }]);
  // The person was away for all but the first half minute.
  expect(events("Guide Chapter Finish")).toEqual([
    {
      chapter: "get-ready",
      route: "new-hosted",
      active: "under-5-minutes",
      total: "1-to-4-hours",
    },
  ]);

  expect(events("Guide Glucose")).toEqual([]);
  for (const step of [...chapter("site").steps, ...chapter("first-reading").steps]) {
    openStep(step.id);
    await press("I see this");
  }
  const glucose = { route: "new-hosted", active: "under-5-minutes", total: "1-to-4-hours" };
  expect(events("Guide Glucose")).toEqual([glucose]);

  // Another sensor and back is no second first glucose.
  guide.answer("glucose", ["libre2"]);
  for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
  expect(events("Guide Glucose")).toHaveLength(1);
  expect(events("Guide Plan")).toHaveLength(1);
});

it("counts the time that a person uses a part, also over a reload", async () => {
  plan(NEW);
  const [ready] = chapter("get-ready").steps;
  openStep(ready.id);
  for (let minute = 0; minute < 6; minute += 0.25) {
    window.dispatchEvent(new Event("pointermove"));
    await vi.advanceTimersByTimeAsync(MINUTE / 4);
  }
  close();
  const reloaded = new SetupGuide();
  reloaded.start();
  reloaded.finish(ready);
  expect(events("Guide Chapter Finish")[0]).toMatchObject({ active: "5-to-15-minutes" });
});

it("keeps the time when the tab goes to the background", async () => {
  plan(NEW);
  openStep(chapter("get-ready").steps[0].id);
  const kept = () => JSON.parse(localStorage.getItem(TIMES)!).chapters["get-ready"].active;
  await vi.advanceTimersByTimeAsync(10_000);
  expect(kept()).toBe(0);
  document.dispatchEvent(new Event("visibilitychange"));
  expect(kept()).toBe(10_000);
});

it("follows a plan that another tab cleared", () => {
  plan(NEW);
  openStep(chapter("get-ready").steps[0].id);
  const other = new SetupGuide();
  other.start();
  other.clear();
  for (const key of ["nocturne-docs:setup-guide", TIMES]) guide.sync({ key, newValue: null });
  close();
  expect(localStorage.getItem(TIMES)).toBeNull();
  sent = [];
  plan(NEW);
  expect(events("Guide Plan")).toHaveLength(1);
});

it("does not count again a plan from before, when the switch was off on another page", () => {
  plan(NEW);
  guide.finish(chapter("get-ready").steps[0]);
  setCounts(false);
  expect(localStorage.getItem(TIMES)).toBeNull();
  setCounts(true);
  sent = [];
  const later = new SetupGuide();
  later.start();
  const [step] = later.plan.chapters[0].steps;
  later.opened(later.find(step.id)!, false);
  expect(events("Guide Chapter Start")).toEqual([]);
});

it("does not count again after the switch on another page, when the guide stays in memory", () => {
  guide.start();
  plan(NEW);
  setCounts(false);
  for (const id of ["get-ready", "site", "first-reading"] as const) {
    for (const step of chapter(id).steps) guide.finish(step);
  }
  setCounts(true);
  sent = [];
  const { id } = chapter("site").steps[0];
  Object.assign(page, { url: new URL(`https://docs.example.com/docs/setup-guide#step/${id}`) });
  show(GuidePage, {});
  expect(text()).toContain("I see this");
  guide.answer("glucose", ["libre2"]);
  for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
  expect(events("Guide Chapter Start")).toEqual([]);
  expect(events("Guide Glucose")).toEqual([]);
});

it("counts a pageview for another page and for the first one, and not for another screen", () => {
  const at = (path: string) => new URL(path, "https://docs.example.com");
  trackPageview(undefined, at("/docs"));
  trackPageview(at("/docs"), at("/docs/setup-guide"));
  expect(sent).toHaveLength(2);
  trackPageview(at("/docs/setup-guide#map"), at("/docs/setup-guide#print"));
  expect(sent).toHaveLength(2);
});

it("does not call it stuck when other people still use Nightscout", () => {
  plan({ ...NEW, start: ["both"] });
  const steps = guide.plan.chapters.flatMap((other) => other.steps);
  openStep(steps.find(({ kind }) => kind === "check-nobody-uses-nightscout")!.id, true);
  expect(text()).not.toBe("");
  expect(events("Guide Stuck")).toEqual([]);
});

it("says where a person is stuck, with the one product of the step", () => {
  plan(NEW);
  const step = chapter("insulin").steps[1];
  openStep(step.id, true);
  expect(events("Guide Stuck")).toEqual([
    { chapter: "insulin", step: step.kind, product: "glooko", route: "new-hosted" },
  ]);
});

it("does not count a plan again on the device that a link brings it to", () => {
  plan(NEW);
  const fragment = copyFragment(guide);
  sent = [];
  guide.clear();
  guide.adopt(readCopy(fragment)!);
  guide.reachMap();
  expect(sent).toEqual([]);
});

describe("a plan from before", () => {
  const finishAll = () => {
    for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
  };
  const byLink = () => guide.adopt(readCopy(copyFragment(guide))!);
  const bySwitch = () => {
    for (const on of [false, true]) {
      show(CountNote, {});
      document.querySelector<HTMLElement>("[role=switch]")!.click();
      expect(counts()).toBe(on);
    }
  };

  it.each([
    ["a link", byLink],
    ["the switch", bySwitch],
  ])("does not count again after %s", (_, move) => {
    plan(NEW);
    for (const step of [...chapter("get-ready").steps, ...chapter("site").steps])
      guide.finish(step);
    const [seen] = chapter("first-reading").steps;
    guide.finish(seen);
    expect(events("Guide Glucose")).toHaveLength(1);
    sent = [];
    move();
    openStep(chapter("get-ready").steps[0].id);
    guide.reachMap();
    guide.answer("glucose", ["libre2"]);
    finishAll();
    expect(events("Guide Plan")).toEqual([]);
    expect(events("Guide Glucose")).toEqual([]);
    expect(events("Guide Chapter Start")).toEqual([]);
  });

  it.each([
    ["a link", byLink],
    ["the switch", bySwitch],
  ])("counts what comes after %s, without a time that nobody knows", async (_, move) => {
    plan(NEW);
    guide.finish(chapter("site").steps[0]);
    sent = [];
    move();
    openStep(chapter("site").steps[1].id);
    await press("I see this");
    finishAll();
    expect(events("Guide Chapter Finish")).toContainEqual({ chapter: "site", route: "new-hosted" });
    expect(events("Guide Glucose")).toEqual([{ route: "new-hosted" }]);
  });
});

describe("an event", () => {
  const SECRETS = /zebedee|hunter2|copy=|plan=|#/i;

  it.each<[string, Answers]>([
    ["a new site", NEW],
    ["a move", { ...NEW, start: ["nightscout"], runner: ["loop"] }],
    ["both", { ...NEW, start: ["both"] }],
    ["a server", { ...NEW, hosting: ["self-hosted"], server: ["linux"] }],
  ])(
    "never has what a person typed, a link of a plan or more than one product: %s",
    async (_name, answers) => {
      const products = new Set<string>(PRODUCTS.map(({ id }) => id));
      plan(answers);
      guide.call("Zebedee");
      docsSite.set("zebedee.example.com");
      Object.assign(page, {
        url: new URL(
          `https://docs.example.com/docs/setup-guide?name=Zebedee${copyFragment(guide)}`
        ),
      });
      window.history.replaceState(null, "", `?name=Zebedee${copyFragment(guide)}`);
      trackPageview(undefined, new URL(window.location.href));
      show(PlanMap, {});
      show(DeviceScreen, {});
      await press("Copy the link");
      for (const { steps } of guide.plan.chapters) {
        for (const { id, kind } of steps) {
          if (kind !== "check-nobody-uses-nightscout") openStep(id, true);
          openStep(id);
          await press("I see this").catch(() => press("Nobody uses it now"));
        }
      }
      expect(sent.length).toBeGreaterThan(25);
      for (const [event, { u, props }] of sent) {
        const all = JSON.stringify([event, u, props]);
        expect(all).not.toMatch(SECRETS);
        const named = Object.values(props).filter((value) => products.has(value));
        expect(named.length, all).toBeLessThanOrEqual(1);
        expect(Object.values(props).join(" "), all).not.toContain("dexcom-g7");
      }
    }
  );

  it("drops a value that is not in the list, whatever sends it", () => {
    const props = {
      chapter: "alerts",
      route: "Zebedee",
      product: "dexcom.loop",
      step: "#copy=plan",
    };
    expect(allowedProps("Guide Stuck", props)).toEqual({ chapter: "alerts" });
    expect(allowedProps("Guide Chapter Finish", { active: "7 minutes" })).toEqual({});
  });
});

it("has a range for each time, and a route for each way", () => {
  expect([0, 5, 15, 60, 240, 1440, 10_080].map((minutes) => rangeOf(minutes * MINUTE))).toEqual([
    ...TIME_RANGES,
  ]);
  for (const start of ["new", "nightscout", "nocturne", "both"]) {
    for (const hosting of [["hosted"], ["self-hosted"], []]) {
      guide.clear();
      plan({ ...NEW, start: [start], hosting });
    }
  }
  expect(new Set(events("Guide Plan").map(({ route }) => route))).toEqual(new Set(GUIDE_ROUTES));
});

describe("the switch", () => {
  it("stops every event and visit of the site, and deletes the times", async () => {
    plan(NEW);
    openStep(chapter("get-ready").steps[0].id);
    expect(sent.length).toBeGreaterThan(0);
    show(CountNote, {});
    expect(text()).toContain("never has a name, an address that you enter, a password");
    document.querySelector<HTMLElement>("[role=switch]")!.click();
    expect(counts()).toBe(false);
    expect(localStorage.getItem(TIMES)).toBeNull();
    // The script of Plausible reads the same key.
    expect(localStorage.getItem("plausible_ignore")).toBe("true");

    sent = [];
    trackPageview(undefined, new URL("https://docs.example.com/docs"));
    openStep(chapter("site").steps[0].id);
    await press("I see this");
    expect(sent).toEqual([]);
    expect(localStorage.getItem(TIMES)).toBeNull();

    show(CountNote, {});
    document.querySelector<HTMLElement>("[role=switch]")!.click();
    expect(counts()).toBe(true);
  });
});
