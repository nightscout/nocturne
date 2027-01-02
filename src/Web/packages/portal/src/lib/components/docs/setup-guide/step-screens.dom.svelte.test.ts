import { flushSync } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { goto } from "$app/navigation";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import {
  close,
  control,
  isOff,
  opened,
  press,
  show,
  text,
  type,
} from "#lib/test-stubs/guide-screen.js";
import ChapterDone from "./ChapterDone.svelte";
import CompleteScreen from "./CompleteScreen.svelte";
import { guide } from "./guide.svelte.js";
import { matrix } from "./matrix.js";
import OnePage from "./OnePage.svelte";
import type { ChapterId, PlanStep } from "./plan.js";
import PlanMap from "./PlanMap.svelte";
import { product, SENSOR_ACCOUNT, type StepKind } from "./products.js";
import QuestionScreen from "./QuestionScreen.svelte";
import { questionText } from "./question-text.svelte.js";
import StepScreen from "./StepScreen.svelte";
import { chapterLimits, chapterNeeds, chapterResult, stepText } from "./steps.svelte.js";
import { chapterTitle, limitText, noWayText, phoneText } from "./text.svelte.js";
import type { Answers, QuestionId } from "./types.js";
import WelcomeBack from "./WelcomeBack.svelte";

const NEW: Answers = {
  start: ["new"],
  glucose: ["dexcom-g7"],
  insulin: ["pen"],
  places: ["bed"],
  displays: ["clock"],
  people: ["nobody"],
  more: ["nothing"],
  hosting: ["hosted"],
};
const MOVING: Answers = {
  ...NEW,
  start: ["nightscout"],
  insulin: ["pump"],
  pump: ["omnipod-5"],
  runner: ["loop"],
};

function plan(answers: Answers, name = "") {
  for (const [id, options] of Object.entries(answers)) guide.answer(id as QuestionId, options);
  if (name) {
    guide.answer("who", ["caregiver"]);
    guide.call(name);
  }
  guide.reachMap();
}
const chapter = (id: ChapterId) => guide.plan.chapters.find((other) => other.id === id)!;
function finish(...ids: ChapterId[]) {
  for (const id of ids) for (const step of chapter(id).steps) guide.finish(step);
}
const stepOf = (kind: StepKind) =>
  guide.plan.chapters.flatMap(({ steps }) => steps).find((step) => step.kind === kind)!;
const showStep = (step: PlanStep, stuck = false) =>
  show(StepScreen, { place: guide.find(step.id)!, stuck });
const says = (step: PlanStep) => stepText(step, guide.find(step.id)!.chapter.id, guide.stepReader);

beforeEach(() => {
  guide.clear();
  vi.mocked(goto).mockClear();
});
afterEach(close);

describe("the map", () => {
  it("shows the next part, what the person needs, the stop line and the rest", async () => {
    plan(NEW);
    show(PlanMap, {});
    expect(document.querySelector("#map-next")?.textContent).toBe(chapterTitle("get-ready"));
    expect(document.querySelectorAll("[aria-labelledby=map-next] li").length).toBe(1);
    expect(document.querySelector("#map-needed")?.textContent).toContain("until glucose shows");
    const needed = document.querySelectorAll("[aria-labelledby=map-needed] li");
    expect(needed).toHaveLength(2);
    expect(text()).toContain("you can stop there");

    await press("Start this part");
    expect(opened()).toEqual([`step/${chapter("get-ready").steps[0].id}`]);
  });

  it("says what is covered, and by what", () => {
    plan({ ...MOVING, start: ["new"] });
    show(PlanMap, {});
    const covered = document.querySelector("[aria-labelledby=map-covered]")?.textContent;
    expect(covered).toContain("Dexcom G7");
    expect(covered).toContain("Omnipod 5");
    expect(covered).toContain("Loop");
  });

  it("asks an open question before the part that needs it, and lets the person go on", async () => {
    plan({ ...NEW, glucose: [] });
    guide.leaveOpen("glucose");
    show(PlanMap, {});
    await press(guide.question("glucose").title);
    await press("Go on without an answer");
    expect(opened()).toEqual(["glucose", `step/${chapter("site").steps[0].id}`]);
  });

  it("offers a part that was left for later again, and never as the next one", async () => {
    plan(NEW);
    finish("get-ready", "site", "first-reading");
    guide.setAside(chapter("alerts"));
    show(PlanMap, {});
    expect(document.querySelector("#map-next")?.textContent).toBe(chapterTitle("followers"));
    expect(text()).toContain("You left this part for later.");
    await press(chapterTitle("alerts"));
    expect(guide.aside).toEqual([]);
  });

  it("promises no reading for a sensor that Nocturne cannot read", () => {
    plan({ ...NEW, glucose: ["dexcom-one-plus"] });
    show(PlanMap, {});
    expect(document.querySelector("#map-next")?.textContent).toBe(chapterTitle("site"));
    expect(text()).not.toContain("Glucose then shows in Nocturne");
    expect(document.querySelector("#map-needed")?.textContent).not.toContain("glucose");
    // It stands before the part that can cost the person time or money.
    const said = document.querySelector("[data-unreadable]")!;
    expect(said.textContent).toBe(noWayText("Dexcom ONE+", false));
    const next = document.querySelector("#map-next")!;
    expect(said.compareDocumentPosition(next)).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
  });

  it("says without a phone what that means, on the map and on paper", async () => {
    plan({ ...NEW, phone: ["none"], app: ["no-app"] });
    show(PlanMap, {});
    expect(document.querySelector("[data-unreadable]")!.textContent).toBe(guide.unreadable);
    expect(text()).not.toContain("Glucose then shows in Nocturne");
    await press("Select a phone");
    expect(opened().at(-1)).toBe("phone");
    show(OnePage, {});
    expect(text()).toContain(guide.unreadable!);
    expect(text()).not.toContain("Turn on Share");
  });

  it.each([
    ["of an older plan", []],
    ["that they skipped", ["not-sure"]],
  ])("asks a person without a phone about the app %s, on the map", async (_, app) => {
    const seen = { places: ["phone"], displays: ["phone-browser"] };
    plan({ ...NEW, ...seen, phone: ["none"], app });
    show(PlanMap, {});
    expect(text()).not.toContain("Do not expect glucose");
    expect(text()).toContain(phoneText());
    await press("Which app reads your sensor?");
    expect(opened().at(-1)).toBe("app");
    show(OnePage, {});
    expect(text()).toContain(phoneText());
    expect(text()).not.toContain("Do not expect glucose");
    expect(text()).toContain("On your phone.");
    expect(text()).not.toContain("On the phone that shows the glucose");
  });

  it("leads from a sensor that Nocturne cannot read to the other apps", async () => {
    plan({ ...NEW, glucose: ["dexcom-one-plus"], app: ["maker-app"] });
    show(PlanMap, {});
    await press("Select another sensor app");
    expect(opened().at(-1)).toBe("app");
    guide.answer("app", ["zukka"]);
    expect(guide.unreadable).toBeUndefined();
  });

  it("does not offer a new site to a person who has one", () => {
    plan({ ...NEW, start: ["nocturne"], glucose: ["dexcom-one-plus"] });
    show(PlanMap, {});
    expect(document.querySelector("[data-unreadable]")?.textContent).toBe(
      noWayText("Dexcom ONE+", true)
    );
  });

  it("does not say that a skipped sensor has no way", () => {
    plan({ ...NEW, glucose: [] });
    guide.leaveOpen("glucose");
    show(PlanMap, {});
    const needed = document.querySelector("[aria-labelledby=map-needed]")!.textContent!;
    expect(needed).toContain(chapterTitle("first-reading"));
    expect(needed).toContain("It needs an answer first.");
    expect(needed).not.toContain("It waits");
    expect(document.querySelector("[data-unreadable]")).toBeNull();
  });

  it("does not offer to go on when the next part asks another question", () => {
    plan({ ...NEW, glucose: [], hosting: [] });
    guide.leaveOpen("glucose");
    guide.leaveOpen("hosting");
    show(PlanMap, {});
    expect(control(guide.question("glucose").title)).toBeDefined();
    expect(control("Go on without an answer")).toBeUndefined();
  });

  it("still offers the other parts when only the reading waits for the answer", async () => {
    plan({ ...NEW, glucose: [] });
    guide.leaveOpen("glucose");
    finish("site");
    show(PlanMap, {});
    await press("Go on without an answer");
    expect(opened()).toEqual([`step/${chapter("alerts").steps[0].id}`]);
  });

  it("says that Oracle wants a payment card before the installation starts", () => {
    plan({ ...NEW, hosting: ["self-hosted"], server: ["oracle-cloud"] });
    show(PlanMap, {});
    const next = document.querySelector("[aria-labelledby=map-next]")!.textContent;
    expect(next).toContain("Oracle verifies a payment card");
  });
});

describe("a step", () => {
  it("has one instruction, the device, what the person sees, and two answers", async () => {
    plan(NEW);
    const [step] = chapter("get-ready").steps;
    showStep(step);
    expect(document.querySelector("h1")?.textContent?.trim()).toBe(says(step).title);
    expect(text()).toContain(says(step).sees);
    await press("It does not look like this");
    await press("I see this");
    expect(guide.isDone(step)).toBe(true);
    expect(opened()).toEqual([`stuck/${step.id}`, "done/get-ready"]);
  });

  it("opens the exact screen on the person's own site, only with its address", async () => {
    plan(MOVING);
    const step = stepOf("create-app-token");
    showStep(step);
    const action = says(step).action!;
    expect(isOff(action.label)).toBe(true);
    expect(text()).toContain("Enter the address of your site first");
    // The answer below is never dead.
    expect(isOff("I see this")).toBe(false);

    await type("#docs-site", "sam.example.com");
    expect(control(action.label)?.getAttribute("href")).toBe(
      "https://sam.example.com/settings/connectors?connect=loop"
    );
    await press("Open it on another device");
    const code = () => document.querySelector("img[src^=data]")?.getAttribute("src");
    await vi.waitFor(() => expect(code()).toBeTruthy());
    const before = code();
    await type("#docs-site", "other.example.com");
    await vi.waitFor(() => expect(code()).toBeTruthy());
    await vi.waitFor(() => expect(code()).not.toBe(before));
  });

  it("opens the token box with only the id of the app, and has its picture below the button", async () => {
    plan({ ...MOVING, places: ["phone", "home"], displays: ["sugarmate"] });
    const step = stepOf("create-read-token");
    showStep(step);
    await type("#docs-site", "sam.example.com");
    const link = control(says(step).action!.label)!;
    expect(link.getAttribute("href")).toBe(
      "https://sam.example.com/settings/connectors?create-token=sugarmate"
    );
    const picture = document.querySelector("img[src*='api-token-sugarmate']")!;
    expect(link.compareDocumentPosition(picture)).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
  });

  it("opens the code below the whole row, and keeps room for both labels of its button", async () => {
    plan(MOVING);
    showStep(stepOf("create-app-token"));
    await type("#docs-site", "sam.example.com");
    const button = control("Open it on another device")!;
    const row = button.parentElement!;
    const before = [...row.children];
    const labels = button.textContent!.replace(/\s+/g, " ").trim();
    await press("Open it on another device");
    const code = await vi.waitFor(() => {
      const image = document.querySelector("img[src^=data]");
      expect(image).not.toBeNull();
      return image!;
    });
    expect(row.contains(code)).toBe(false);
    expect([...row.children]).toEqual(before);
    expect(button.textContent!.replace(/\s+/g, " ").trim()).toBe(labels);
    const read = [...button.querySelectorAll("span span")].filter(
      (label) => !label.classList.contains("invisible")
    );
    expect(read.map((label) => label.textContent)).toEqual(["Hide the code"]);
  });

  it("has a way back to the setup only when the address is known, always in the same tab", async () => {
    plan(NEW);
    const step = stepOf("connect-in-setup");
    showStep(step);
    expect(control("Open my site")).toBeUndefined();
    expect(document.querySelector("#docs-site")).toBeNull();

    showStep(stepOf("open-site"));
    await type("#docs-site", "sam.example.com");
    const visits: string[] = [];
    const focus = vi.fn();
    const location = {
      get href() {
        // A browser refuses to say which page of another site is open.
        if (visits.length > 0) throw new DOMException("", "SecurityError");
        return "about:blank";
      },
      set href(url: string) {
        visits.push(url);
      },
    };
    const tab = vi.spyOn(window, "open").mockReturnValue({ location, focus } as unknown as Window);
    // The first visit is a link, so that a corrected address opens too.
    const first = control("Open my site")!;
    await press("Open my site");
    expect(tab).not.toHaveBeenCalled();
    expect(first.getAttribute("rel")).not.toMatch(/noopener|noreferrer/);

    showStep(step);
    await press("Open my site");
    expect(visits).toEqual(["https://sam.example.com/setup#plan=dexcom.clock"]);
    await press("Open my site");
    // A second visit loads the page again, and what the person typed there is gone.
    expect(visits).toHaveLength(1);
    expect(focus).toHaveBeenCalledOnce();
    for (const [, name] of tab.mock.calls) expect(name).toBe(first.getAttribute("target"));
    tab.mockRestore();
  });

  it("does not make the answer the main thing while the site is not open", () => {
    plan(NEW);
    showStep(stepOf("open-site"));
    expect(isOff("Open my site")).toBe(true);
    expect(control("I see this")?.className).not.toContain("bg-primary");
    expect(isOff("I see this")).toBe(false);
  });

  it("says at the start of a part what it needs and what its limits are", () => {
    plan({ ...NEW, insulin: ["pump"], pump: ["omnipod-5"], runner: ["SmartAdjust"] });
    const part = chapter("insulin");
    const said = [...chapterLimits(part), ...chapterNeeds(part).flatMap(({ needs }) => needs)];
    expect(said.length).toBeGreaterThan(2);
    showStep(part.steps[0]);
    for (const line of said) expect(text()).toContain(line);
    expect(text()).toContain("The data of the Omnipod 5 goes to Glooko");
    showStep(part.steps[1]);
    for (const line of said) expect(text()).not.toContain(line);
  });

  it("has each limit of a part on one step: the first one of its product, or of the part", () => {
    let parts = 0;
    for (const answers of [
      { ...MOVING, runner: ["trio"], places: ["computer"], displays: ["windows-widget"] },
      { ...MOVING, runner: ["SmartAdjust"], places: ["computer"], displays: ["windows-widget"] },
      { ...NEW, glucose: ["meter"] },
    ]) {
      guide.clear();
      plan(answers);
      for (const part of guide.plan.chapters.filter(({ limits }) => limits.length > 0)) {
        const shown = part.steps.map((step) => {
          showStep(step);
          return text();
        });
        for (const limit of part.limits) {
          const at = shown.flatMap((said, i) => (said.includes(limitText(limit)) ? [i] : []));
          const about = part.steps.findIndex(
            ({ product: id }) => id && product(id).limits.includes(limit)
          );
          expect(at, `${part.id} ${limit}`).toEqual([Math.max(about, 0)]);
        }
        parts++;
      }
    }
    expect(parts).toBeGreaterThan(4);
  });

  it("goes from the new site to its first reading at once", async () => {
    plan(NEW);
    finish("get-ready");
    const { steps } = chapter("site");
    for (const step of steps.slice(0, -1)) guide.finish(step);
    showStep(steps.at(-1)!);
    await press("I see this");
    expect(opened()).toEqual([`step/${chapter("first-reading").steps[0].id}`]);
  });

  it("can wait after the first reading, and not before", async () => {
    plan(NEW);
    showStep(chapter("site").steps[0]);
    expect(control("Leave this part for later")).toBeUndefined();
    showStep(chapter("alerts").steps[0]);
    await press("Leave this part for later");
    expect(guide.aside).toEqual(["alerts"]);
    expect(opened()).toEqual(["map"]);
  });

  it("asks who still looks at Nightscout before a sender moves", async () => {
    plan(MOVING);
    const step = stepOf("check-nobody-uses-nightscout");
    showStep(step);
    await press("Someone still uses it");
    expect(guide.isDone(step)).toBe(false);
    showStep(step, true);
    expect(text()).toContain("Move the other people first");
    await press("Leave Loop as it is for now");
    expect(guide.aside).toEqual(["glucose"]);
    showStep(step, true);
    await press("Everyone has moved");
    expect(guide.isDone(step)).toBe(true);
  });
});

describe("the end of a part", () => {
  it("says that it is safe to stop only after the reading that the person saw", () => {
    plan(NEW);
    finish("get-ready");
    show(ChapterDone, { chapter: chapter("get-ready") });
    expect(text()).not.toContain("You can stop here, today or for good");
    finish("site", "first-reading");
    show(ChapterDone, { chapter: chapter("first-reading") });
    expect(text()).toContain("You can stop here, today or for good");
    expect(text()).toContain("Keep the alarms");
  });

  it("is one last screen when nothing is left, and Nightscout can stay on", async () => {
    plan(MOVING);
    const rest = guide.plan.chapters
      .map(({ id }) => id)
      .filter((id) => id !== "turn-off-nightscout");
    finish(...rest);
    expect(guide.complete).toBe(true);
    const last = guide.plan.chapters
      .filter(({ id }) => id !== "turn-off-nightscout")
      .flatMap(({ steps }) => steps)
      .at(-1)!;
    guide.done = guide.done.filter((id) => id !== last.id);
    expect(guide.complete).toBe(false);
    showStep(last);
    await press("I see this");
    expect(opened()).toEqual(["complete"]);
    show(CompleteScreen, {});
    expect(text()).toContain("Nightscout can stay on");
  });

  /** Everything that the plan has to do, and nothing else. */
  function finishAll() {
    for (const { id, steps } of guide.plan.chapters) {
      if (id !== "turn-off-nightscout") for (const step of steps) guide.finish(step);
    }
    expect(guide.complete).toBe(true);
  }

  it.each<[string, Answers]>([
    ["the insulin has no way", { ...MOVING, pump: ["medtrum-nano"], runner: ["TouchCare"] }],
    ["a screen has no way", { ...MOVING, places: ["computer"], displays: ["windows-tray"] }],
  ])("tells a person to leave Nightscout on when %s", (_, answers) => {
    plan(answers);
    finishAll();
    for (const screen of [CompleteScreen, PlanMap]) {
      show(screen, {});
      expect(document.querySelector("h1")?.textContent).toContain("You did all that is possible");
      expect(text()).toContain("Leave Nightscout on");
      expect(text()).not.toContain("Turning it off is optional");
      expect(text()).not.toContain("Nothing else is necessary");
      if (answers.displays?.includes("windows-tray")) {
        expect(text()).not.toContain(`${chapterTitle("followers")}: `);
      }
    }
  });

  it("says what is missing for a sensor that Nocturne cannot read", () => {
    plan({ ...NEW, glucose: ["dexcom-one-plus"] });
    finishAll();
    show(PlanMap, {});
    expect(text()).toContain("You did all that is possible now");
    expect(text()).not.toContain("You left the other parts for later");
    expect(text()).toContain(noWayText("Dexcom ONE+", true));
    expect(text()).not.toContain("You can set up a site");
    expect(text()).not.toContain(`${chapterTitle("get-ready")}: `);
    expect(guide.connections.connected.size).toBe(0);
    show(WelcomeBack, {});
    expect(text()).toContain("You did all that is possible now");
  });

  it("tells a helper that the new owner still has to accept and to set up the alerts", () => {
    plan({ ...NEW, who: ["helper"] });
    finishAll();
    show(CompleteScreen, {});
    expect(text()).toContain("Your part is done");
    expect(text()).toContain("Do not count on an alert");
    expect(text()).not.toContain("Your setup is complete");
  });

  it("does not say that glucose comes before the person saw a reading", () => {
    plan({ ...NEW, start: ["nocturne"] });
    finish("glucose");
    expect(chapterResult(chapter("glucose"), guide.stepReader)).not.toContain("comes to Nocturne");
    expect(guide.connections.connected.size).toBe(0);
  });

  it("draws the lines of what it connected one time", () => {
    plan(NEW);
    finish("get-ready", "site", "first-reading");
    guide.light(chapter("first-reading"));
    expect([...guide.lit].sort()).toEqual(["dexcom", "nocturne"]);
    show(ChapterDone, { chapter: chapter("first-reading") });
    expect(guide.lit).toEqual([]);
  });
});

it("welcomes a person back at their next step", async () => {
  plan(NEW);
  finish("get-ready");
  show(WelcomeBack, {});
  const step = guide.nextStep(guide.next!)!;
  expect(text()).toContain(says(step).title);
  await press("Continue");
  expect(opened()).toEqual([`step/${step.id}`]);
});

describe("what leaves the guide", () => {
  const NAME = "Zebedee";
  const SITE = "zebedee.example.com";

  it("has no name and no address in the question for other people", async () => {
    for (const answers of [NEW, MOVING]) {
      guide.clear();
      plan(answers, NAME);
      docsSite.set(SITE);
      for (const { id, steps } of guide.plan.chapters) {
        for (const step of steps) {
          const question = questionText(guide, chapter(id), step, []);
          expect(question).not.toMatch(/zebedee|example\.com/i);
          expect(question).toContain("Dexcom G7");
        }
      }
    }
    const step = stepOf("connect-nightscout-in-setup");
    // The person sees the name on the screen itself.
    expect(JSON.stringify(says(step))).toContain(NAME);

    const copied: string[] = [];
    vi.stubGlobal("navigator", {
      clipboard: { writeText: async (t: string) => void copied.push(t) },
    });
    showStep(step, true);
    const [where] = document.querySelectorAll("details");
    where.open = true;
    where.dispatchEvent(new Event("toggle"));
    flushSync();
    await press("Copy my question");
    vi.unstubAllGlobals();
    expect(copied).toHaveLength(1);
    expect(copied[0]).toContain(says(step).stops![0].where);
    expect(copied[0]).not.toMatch(/zebedee|example\.com/i);
  });

  it("has no name and no address in the address bar or in a link to another site", async () => {
    plan(MOVING, NAME);
    docsSite.set(SITE);
    for (const { steps } of guide.plan.chapters) {
      for (const step of steps) {
        for (const stuck of [false, true]) {
          if (stuck && step.kind === "check-nobody-uses-nightscout") continue;
          showStep(step, stuck);
          for (const link of document.querySelectorAll("a")) {
            const href = link.getAttribute("href")!;
            if (href.startsWith(`https://${SITE}/`)) expect(href).not.toMatch(/Zebedee|name=/);
            else expect(href).not.toMatch(/zebedee/i);
          }
        }
        await press("It works now")
          .catch(() => press("Everyone has moved"))
          .catch(() => undefined);
      }
    }
    expect(opened().length).toBeGreaterThan(10);
    expect(opened().join(" ")).not.toMatch(/zebedee|example\.com/i);
  });
});

it("prints the plan, and leaves the name out when the person wants that", async () => {
  plan(NEW, "Sam");
  show(OnePage, {});
  expect(text()).toContain("Nocturne setup for Sam");
  // The paper is not the phone that shows the guide.
  expect(text()).not.toContain("On this phone");
  expect(text()).toContain(chapterResult(chapter("first-reading"), guide.stepReader));
  document.querySelector<HTMLElement>("#print-name")!.click();
  flushSync();
  expect(document.querySelector("ol")!.textContent).not.toContain("Sam");
  expect(document.querySelector("h1")!.textContent).not.toContain("Sam");
});

describe("a doubt about a product", () => {
  const DOUBT = /nobody checked|not checked|could not confirm|unconfirmed/i;
  /** The card of the choice, the map, the plan on paper, and each step with its help open. */
  function screens(answers: Answers, card: QuestionId): string[] {
    plan(answers);
    const shown: string[] = [];
    const see = () => shown.push(text());
    show(QuestionScreen, { id: card });
    see();
    show(PlanMap, {});
    see();
    show(OnePage, {});
    see();
    for (const step of guide.plan.chapters.flatMap(({ steps }) => steps)) {
      showStep(step, true);
      see();
    }
    return shown;
  }

  it("is nowhere for an app that uses the Nightscout contract", () => {
    const places = ["phone", "bed"];
    for (const id of ["sugarmate", "sugarpixel", "nightwatch"] as const) {
      guide.clear();
      const shown = screens({ ...NEW, places, displays: [id] }, "displays");
      expect(shown.length).toBeGreaterThan(4);
      expect(shown.filter((said) => said.includes(product(id).name)).length, id).toBeGreaterThan(3);
      expect(
        shown.filter((said) => DOUBT.test(said)),
        id
      ).toEqual([]);
      expect(JSON.stringify(product(id)), id).toContain('"supported"');
    }
  });

  it("stays for a sensor that nobody checked", () => {
    const [sensor] = matrix.sensors.filter(({ id }) => SENSOR_ACCOUNT[id] === null);
    const shown = screens({ ...NEW, glucose: [sensor.id] }, "glucose");
    expect(shown[0]).toContain("Nobody checked yet that Nocturne can read it directly.");
    expect(shown.slice(1).some((said) => DOUBT.test(said))).toBe(true);
  });
});
