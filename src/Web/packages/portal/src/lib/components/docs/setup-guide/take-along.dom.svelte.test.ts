import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import QRCode from "qrcode";
import { readPlanFragment } from "@nocturne/app/constants/setup-plan";
import { goto } from "$app/navigation";
import { page } from "$app/state";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { close, control, opened, press, show, text } from "#lib/test-stubs/guide-screen.js";
import DeviceScreen from "./DeviceScreen.svelte";
import { guide } from "./guide.svelte.js";
import OnePage from "./OnePage.svelte";
import { endOf, readCopy } from "./plan-copy.js";
import PlanMap from "./PlanMap.svelte";
import SetupGuide from "./SetupGuide.svelte";
import StepScreen from "./StepScreen.svelte";
import { chapterTitle } from "./text.svelte.js";
import type { Answers, QuestionId } from "./types.js";

// nocturne-release.dom.svelte.test.ts has the texts for a release that does not read the plan.
vi.mock("#lib/data/nocturne-release.js", () => ({ RELEASE_KNOWS_GUIDE: true }));

const NAME = "Zebedee";
const SITE = "zebedee.example.com";
const PLAN: Answers = {
  who: ["caregiver"],
  start: ["nightscout"],
  glucose: ["dexcom-g7"],
  insulin: ["pump"],
  pump: ["omnipod-5"],
  runner: ["loop"],
  places: ["bed"],
  displays: ["clock"],
  people: ["family"],
  more: ["nothing"],
  hosting: ["hosted"],
};

function plan(answers: Answers) {
  for (const [id, options] of Object.entries(answers)) guide.answer(id as QuestionId, options);
  guide.reachMap();
}
const steps = () => guide.plan.chapters.flatMap((chapter) => chapter.steps);

/** Each text that got into a code. */
function codes(): string[] {
  const drawn: string[] = [];
  vi.spyOn(QRCode, "toDataURL").mockImplementation(async (content: unknown) => {
    drawn.push(String(content));
    return "data:,";
  });
  return drawn;
}

function visit(hash = "") {
  Object.assign(page, { url: new URL(`https://docs.example.com/docs/setup-guide?ref=x${hash}`) });
}

beforeEach(() => {
  window.scrollTo = () => {};
  guide.clear();
  visit();
  vi.mocked(goto).mockClear();
});
afterEach(() => {
  close();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe("the link for another device", () => {
  beforeEach(() => {
    plan(PLAN);
    guide.call(NAME);
    docsSite.set(SITE);
    for (const step of steps().slice(0, 4)) guide.finish(step);
  });

  it("has the answers and the steps, as a code and as a text, and nothing that a person typed", async () => {
    const drawn = codes();
    const copied: string[] = [];
    vi.stubGlobal("navigator", {
      clipboard: { writeText: async (link: string) => void copied.push(link) },
    });
    show(DeviceScreen, {});
    await press("Copy the link");

    expect(copied).toHaveLength(1);
    expect(drawn).toEqual(copied);
    const link = new URL(copied[0]);
    expect(link.href).toMatch(/^https:\/\/docs\.example\.com\/docs\/setup-guide#copy=/);
    expect(readCopy(link.hash)).toMatchObject({ answers: guide.answers, done: guide.done });
    expect(decodeURIComponent(link.href)).not.toMatch(/zebedee/i);
    expect(link.href).not.toContain("plan=dexcom");
  });

  it("shows the link when the browser does not copy it", async () => {
    codes();
    vi.stubGlobal("navigator", { clipboard: { writeText: () => Promise.reject(new Error()) } });
    show(DeviceScreen, {});
    expect(document.querySelector("input")).toBeNull();
    await press("Copy the link");
    await vi.waitFor(() =>
      expect(readCopy(new URL(document.querySelector("input")!.value).hash)?.answers).toEqual(
        guide.answers
      )
    );
  });

  it("says that it is a copy of now, and what is in it", () => {
    show(DeviceScreen, {});
    expect(text()).toContain("The link is a copy of your plan as it is now.");
    expect(text()).toContain("which devices and apps you selected");
    expect(text()).toContain("It does not have the name");
  });

  it("is one press away from the plan", async () => {
    show(PlanMap, {});
    await press("Continue on another device");
    expect(opened()).toEqual(["device"]);
  });
});

describe("a plan from a link", () => {
  const ended = (query: string) => `#${query}&end=${endOf(new URLSearchParams(query))}`;
  const HASH = ended("copy=plan&who=caregiver&glucose=dexcom-g7&hosting=hosted");

  it("waits for the answer of the person, and then leaves the address", async () => {
    visit(HASH);
    show(SetupGuide, {});
    expect(guide.begun).toBe(false);
    await press("Use the plan from the link");
    expect(guide.answers.glucose).toEqual(["dexcom-g7"]);
    expect(guide.mapped).toBe(true);
    expect(vi.mocked(goto).mock.lastCall).toEqual([
      "/docs/setup-guide#map",
      { reset: false, replaceState: true },
    ]);
  });

  it("takes the place of another plan only when the person says so, with its name and its site", async () => {
    plan({ who: ["caregiver"], glucose: ["libre2"] });
    guide.call(NAME);
    docsSite.set(SITE);
    const old = { ...guide.answers };
    visit(HASH);
    show(SetupGuide, {});
    expect(text()).toContain("This browser has a plan already");
    await press("Keep my old plan");
    expect(guide.answers).toEqual(old);
    expect(vi.mocked(goto).mock.lastCall?.[1]).toMatchObject({ replaceState: true });

    await press("Use the plan from the link");
    expect(guide.answers.glucose).toEqual(["dexcom-g7"]);
    expect(guide.name).toBe("");
    expect(docsSite.host).toBeNull();
  });

  it("goes on with the questions when the plan was not ready", async () => {
    visit(ended("copy=questions&who=self&start=new"));
    show(SetupGuide, {});
    await press("Use the plan from the link");
    expect(opened()).toEqual(["glucose"]);
  });

  it("is refused with a reason when the link is cut, and the plan that is here stays", async () => {
    plan({ who: ["caregiver"], glucose: ["libre2"] });
    const old = { ...guide.answers };
    for (const length of [1, 3, 20, HASH.length - 1]) {
      visit(HASH.slice(0, length));
      show(SetupGuide, {});
      expect(text()).toContain("This link is not complete");
      expect(text()).toContain("Make a new link on the other device.");
      expect(control("Use the plan from the link")).toBeUndefined();
    }
    await press("Open my plan");
    expect(guide.answers).toEqual(old);
    expect(vi.mocked(goto).mock.lastCall?.[1]).toMatchObject({ replaceState: true });
  });

  it("has the main button for what keeps a plan", () => {
    const main = () => document.querySelector("[data-slot=button].bg-primary")?.textContent?.trim();
    visit(HASH);
    show(SetupGuide, {});
    expect(main()).toBe("Use the plan from the link");
    plan({ glucose: ["libre2"] });
    show(SetupGuide, {});
    expect(main()).toBe("Keep my old plan");
  });
});

describe("the plan for the setup of Nocturne", () => {
  const PLAN_LINK = /[#&?/]plan=/;

  it("is on the buttons to the setup of the person's own site, and in no other link or code", async () => {
    plan(PLAN);
    guide.call(NAME);
    docsSite.set(SITE);
    const drawn = codes();
    const carried = new Set<string>();
    const screens = [
      () => show(PlanMap, {}),
      () => show(DeviceScreen, {}),
      ...steps().flatMap(({ id, kind }) =>
        [false, true]
          .filter((stuck) => !stuck || kind !== "check-nobody-uses-nightscout")
          .map((stuck) => () => show(StepScreen, { place: guide.find(id)!, stuck }))
      ),
    ];
    for (const open of screens) {
      open();
      for (const link of document.querySelectorAll("a")) {
        if (PLAN_LINK.test(link.href)) carried.add(link.href);
        else expect(link.href).not.toContain("plan=");
      }
      if (control("Open it on another device")) await press("Open it on another device");
    }
    expect(carried.size).toBe(1);
    const [link] = carried;
    expect(link.split("#")[0]).toBe(`https://${SITE}/setup`);
    expect(readPlanFragment(new URL(link).hash)).toEqual(
      expect.arrayContaining(["nightscout", "loop", "member-account", "clock"])
    );
    // Loop covers the sensor, and nobody connects it two times.
    expect(link).not.toContain("dexcom");
    expect(drawn.length).toBeGreaterThan(3);
    for (const content of drawn) expect(content).not.toMatch(PLAN_LINK);
  });

  it("is on the map only when the site is there", () => {
    plan(PLAN);
    docsSite.set(SITE);
    show(PlanMap, {});
    expect(control("Open my site with this plan")).toBeUndefined();
    guide.answer("start", ["both"]);
    show(PlanMap, {});
    const link = control("Open my site with this plan")!.getAttribute("href")!;
    expect(link.startsWith(`https://${SITE}/setup#plan=`)).toBe(true);
    expect(link).toContain("loop");
  });

  it("tells nobody to connect an app that sends to Nightscout before the other people moved", () => {
    const wait = "Do not connect an app that sends to Nightscout yet";
    plan({ ...PLAN, start: ["both"] });
    show(PlanMap, {});
    expect(text()).toContain(wait);
    const people = "because people still use Nightscout";
    expect(text()).toContain(people);
    for (const step of guide.plan.chapters.find(({ id }) => id === "followers")!.steps) {
      guide.finish(step);
    }
    show(PlanMap, {});
    expect(text()).toContain(`${wait}. The steps of this plan come first.`);
    expect(text()).not.toContain(people);
    guide.finish(steps().find(({ kind }) => kind === "check-nobody-uses-nightscout")!);
    show(PlanMap, {});
    expect(text()).toContain(wait);
    guide.finish(steps().find(({ kind }) => kind === "check-alerts")!);
    show(PlanMap, {});
    expect(text()).not.toContain(wait);

    // Here the plan has no step to check that yet, because the others cannot move.
    const waits: [Answers, string][] = [
      [{ places: ["computer"], displays: ["windows-tray"] }, "followers"],
      [{ who: ["helper"] }, "new-owner"],
    ];
    for (const [others, reason] of waits) {
      guide.clear();
      plan({ ...PLAN, start: ["both"], ...others });
      expect(steps().map(({ kind }) => kind)).not.toContain("check-nobody-uses-nightscout");
      expect(guide.plan.chapters.flatMap(({ waitsFor }) => waitsFor)).toContain(reason);
      show(PlanMap, {});
      expect(text(), reason).toContain(wait);
    }

    guide.clear();
    const inSetup = (start: string, of: string) => {
      plan({ ...PLAN, start: [start] });
      const { id } = steps().find(({ kind }) => kind === of)!;
      show(StepScreen, { place: guide.find(id)!, stuck: false });
      return text();
    };
    const only = "Connect only Nightscout in the setup";
    expect(inSetup("nightscout", "open-site")).toContain(only);
    expect(inSetup("nightscout", "connect-nightscout-in-setup")).toContain(only);
    expect(inSetup("new", "open-site")).not.toContain(only);
  });

  it("is left out when the setup has no step for anything in it", () => {
    plan({ glucose: ["meter"], insulin: ["pen"], places: ["bed"], displays: ["clock"] });
    expect(guide.products).toEqual([]);
    expect(guide.stepReader.carries).toBe(false);

    // A new site connects Nightscout in its setup. On a site that is there, the guide moves it.
    const views: Answers = { places: ["bed"], displays: ["clock"], hosting: ["hosted"] };
    plan({ ...views, start: ["nightscout"], glucose: [], insulin: [] });
    expect(guide.products).toContain("nightscout");
    guide.answer("start", ["both"]);
    expect(guide.plan.chapters.flatMap((c) => c.steps.map((s) => s.product))).toContain(
      "nightscout"
    );
    expect(guide.products).toEqual([]);
    // Only the guide moves an app away from Nightscout.
    plan({ glucose: ["dexcom-g7"], insulin: ["pump"], pump: ["omnipod-5"], runner: ["loop"] });
    guide.answer("people", ["nobody"]);
    expect(guide.plan.chapters.flatMap((c) => c.steps.map((s) => s.product))).toContain("loop");
    expect(guide.products).toEqual([]);
  });
});

it("says on paper only what is on the paper", () => {
  plan({ ...PLAN, hosting: ["self-hosted"] });
  show(OnePage, {});
  expect(text()).toContain("A domain name for your site.");
  expect(text()).not.toMatch(/\babove\b/);
});

it("marks a finished step on paper with a line, because a browser prints no background", () => {
  plan(PLAN);
  guide.finish(steps()[0]);
  show(OnePage, {});
  const marks = [...document.querySelectorAll("[role=img]")];
  expect(marks.length).toBe(steps().length);
  for (const mark of marks) {
    const done = mark.getAttribute("aria-label") === "Done";
    expect(mark.querySelector("svg") !== null).toBe(done);
    expect(mark.outerHTML).not.toMatch(/\bbg-/);
  }
  expect(marks.filter((mark) => mark.querySelector("svg"))).toHaveLength(1);
});

it("says on paper which part the person left for later, until it is finished", () => {
  plan(PLAN);
  const alerts = guide.plan.chapters.find(({ id }) => id === "alerts")!;
  const LEFT = "You left this part for later.";
  show(OnePage, {});
  expect(text()).not.toContain(LEFT);
  guide.setAside(alerts);
  show(OnePage, {});
  expect(text().split(LEFT)).toHaveLength(2);
  const heading = [...document.querySelectorAll("h2")].find((h) =>
    h.textContent.includes(chapterTitle("alerts"))
  );
  expect(heading?.nextElementSibling?.textContent).toBe(LEFT);
  for (const step of alerts.steps) guide.finish(step);
  show(OnePage, {});
  expect(text()).not.toContain(LEFT);
});
