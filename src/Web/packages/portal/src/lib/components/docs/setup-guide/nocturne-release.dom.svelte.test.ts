import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { close, control, show, text } from "#lib/test-stubs/guide-screen.js";
import DeviceScreen from "./DeviceScreen.svelte";
import { guide } from "./guide.svelte.js";
import OnePage from "./OnePage.svelte";
import PlanMap from "./PlanMap.svelte";
import StepScreen from "./StepScreen.svelte";
import type { Answers, QuestionId } from "./types.js";

const release = vi.hoisted(() => ({ RELEASE_KNOWS_GUIDE: false }));
vi.mock("#lib/data/nocturne-release.js", () => release);

const SITE = "zebedee.example.com";
const PLAN: Answers = {
  who: ["caregiver"],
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
  guide.clear();
  for (const [id, options] of Object.entries(answers)) guide.answer(id as QuestionId, options);
  guide.reachMap();
  docsSite.set(SITE);
}
const steps = () => guide.plan.chapters.flatMap((chapter) => chapter.steps);

afterEach(close);

describe.each([true, false])("when it is %s that the newest release reads the plan", (reads) => {
  /** What only a release that reads the plan has, or does. */
  const PROMISES = {
    step: "brings your plan to the site. Nocturne asks you before it uses the plan.",
    question: "Use the plan from your link?",
    answer: "“Use this plan”. Nocturne then marks what you selected.",
    names: "because the button brings only the names of products",
    map: "Your Nocturne can show what is left of the plan. It asks you before it uses the plan.",
    button: "Open my site with this plan",
  };

  beforeEach(() => {
    window.scrollTo = () => {};
    release.RELEASE_KNOWS_GUIDE = reads;
  });

  /** The words of each screen of a plan, on the way to the site and after it. */
  function everyScreen(answers: Answers): string {
    plan(answers);
    const said: string[] = [];
    const look = () => void said.push(text());
    for (const { id, kind } of steps()) {
      for (const stuck of [false, true]) {
        if (stuck && kind === "check-nobody-uses-nightscout") continue;
        show(StepScreen, { place: guide.find(id)!, stuck });
        look();
      }
    }
    for (const screen of [PlanMap, DeviceScreen, OnePage]) {
      show(screen, {});
      look();
    }
    for (const { steps: own } of guide.plan.chapters.slice(0, 2))
      for (const s of own) guide.finish(s);
    show(PlanMap, {});
    look();
    return said.join(" ");
  }

  it("the guide promises it only then, on every screen and on paper", () => {
    for (const start of ["new", "nightscout"]) {
      for (const hosting of ["hosted", "self-hosted"]) {
        const said = everyScreen({ ...PLAN, start: [start], hosting: [hosting] });
        for (const promise of Object.values(PROMISES)) {
          expect(said.includes(promise), `${start} ${hosting}: ${promise}`).toBe(reads);
        }
        if (!reads) expect(said).not.toMatch(/from your (?:link|plan)|with this plan/i);
        // The address of the button has names of products in both cases.
        expect(said).not.toContain("does not send your answers");
        expect(said.includes("does not know your answers from this guide")).toBe(!reads);
      }
    }
  });

  it("the button to the site and the warnings are there in both cases", () => {
    const wait = "Do not connect an app that sends to Nightscout yet";
    const only = "Connect only Nightscout in the setup. The apps move later";
    plan({ ...PLAN, start: ["both"] });
    show(PlanMap, {});
    expect(text()).toContain(wait);
    const button = control(reads ? PROMISES.button : "Open my site")!;
    expect(button.textContent?.trim()).toBe(reads ? PROMISES.button : "Open my site");
    // An older release ignores the plan in the address, and a newer one asks about it by itself.
    expect(button.getAttribute("href")).toMatch(/\/setup#plan=/);

    plan({ ...PLAN, start: ["nightscout"] });
    for (const kind of ["open-site", "connect-nightscout-in-setup"]) {
      const { id } = steps().find((step) => step.kind === kind)!;
      show(StepScreen, { place: guide.find(id)!, stuck: false });
      expect(text(), kind).toContain(only);
    }
  });

  it("leads Zukka to an app that the release has, and out of a page that never ends", () => {
    const every = (app: string) => everyScreen({ ...PLAN, insulin: ["none"], app: [app] });
    const zukka = every("zukka");
    expect(
      zukka.includes("xDrip4iOS, below “Phone apps”. Nocturne does not have Zukka in its list yet")
    ).toBe(!reads);
    expect(zukka.includes("select “Continue to the last step”")).toBe(reads);
    expect(zukka.includes("I cannot find Zukka")).toBe(reads);
    expect(every("xdrip4ios")).not.toContain("does not have xDrip4iOS");
    // xDrip+ sends its own name, which each release knows.
    plan({ ...PLAN, insulin: ["none"], phone: ["android"], app: ["xdrip"] });
    show(StepScreen, {
      place: guide.find(steps().find((s) => s.kind === "finish-first-run")!.id)!,
      stuck: false,
    });
    expect(text()).toContain(
      `select “${reads ? "Continue to the last step" : "Continue to dashboard"}”`
    );
  });
});
