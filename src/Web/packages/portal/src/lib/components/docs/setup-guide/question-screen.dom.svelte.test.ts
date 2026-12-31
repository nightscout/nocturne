import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { goto } from "$app/navigation";
import {
  close,
  control,
  isOff,
  opened,
  press,
  show as showScreen,
  text,
  type,
} from "#lib/test-stubs/guide-screen.js";
import { guide } from "./guide.svelte.js";
import QuestionScreen from "./QuestionScreen.svelte";
import { noAnswerText } from "./questions.svelte.js";
import type { QuestionId } from "./types.js";

const show = (id: QuestionId) => showScreen(QuestionScreen, { id });

beforeEach(() => {
  guide.clear();
  vi.mocked(goto).mockClear();
});

afterEach(close);

describe("a question", () => {
  it("goes on with an answer, and keeps it at once", async () => {
    show("glucose");
    expect(isOff("Continue")).toBe(true);

    await press("Dexcom G7");
    expect(guide.answers.glucose).toEqual(["dexcom-g7"]);
    await press("Continue");
    expect(opened()).toEqual(["phone"]);
  });

  it("can be skipped, and has help that leads on", async () => {
    show("glucose");
    await press("I'm not sure");
    expect(text()).toContain(guide.question("glucose").help[0]);
    await press("Continue without an answer");
    expect(guide.open).toEqual(["glucose"]);
    show("phone");
    await press("Skip");
    expect(guide.open).toEqual(["glucose", "phone"]);
    expect(opened()).toEqual(["phone", "app"]);
  });

  it("takes the app of the sensor for a person who is not sure which one it is", async () => {
    guide.answer("glucose", ["dexcom-g7"]);
    show("app");
    expect(text()).toContain("Which app reads your sensor?");
    await press("I'm not sure");
    expect(text()).toContain(guide.question("app").help[1]);
    await press("Continue without an answer");
    expect(guide.answers.app).toEqual(["maker-app"]);
    expect(guide.open).toEqual([]);
    expect(opened()).toEqual(["insulin"]);
  });

  it("finds an answer by another word, and says where an answer of another question is", async () => {
    show("glucose");
    await type("input[type=search]", "abbott");
    expect(control("Libre 2")).toBeDefined();
    expect(control("Dexcom G7")).toBeUndefined();

    await type("input[type=search]", "omnipod");
    expect(text()).toContain(guide.question("pump").title);
    await type("input[type=search]", "zzz");
    expect(text()).toContain(noAnswerText("glucose"));
  });

  it("says that a search found nothing in a region that was there before", async () => {
    show("pump");
    const said = document.querySelector("[data-no-answer][aria-live=polite]");
    expect(said?.textContent.trim()).toBe("");
    await type("input[type=search]", "zzz");
    expect(said?.isConnected).toBe(true);
    expect(said?.textContent.trim()).toBe(noAnswerText("pump"));
    // Without a sensor there is no reading, so the rest of the guide does not simply work.
    expect(noAnswerText("glucose")).toContain("cannot connect the sensor");
    expect(noAnswerText("pump")).not.toBe(noAnswerText("glucose"));
  });

  it("has its help above a long list, and below a short one", () => {
    const isAbove = () =>
      Boolean(
        control("I'm not sure")!.compareDocumentPosition(
          document.querySelector("[role=radiogroup]")!
        ) & Node.DOCUMENT_POSITION_FOLLOWING
      );
    show("glucose");
    expect(isAbove()).toBe(true);
    show("start");
    expect(isAbove()).toBe(false);
  });

  it("selects the first answer that an arrow key goes to, also in an empty group", async () => {
    show("start");
    const [first, second] = document.querySelectorAll<HTMLElement>("[role=radio]");
    first.focus();
    expect(guide.answers.start).toBeUndefined();
    const arrow = (more: KeyboardEventInit = {}) =>
      document.activeElement!.dispatchEvent(
        new KeyboardEvent("keydown", { key: "ArrowDown", bubbles: true, ...more })
      );
    for (const shortcut of [{ altKey: true }, { ctrlKey: true }, { metaKey: true }]) {
      arrow(shortcut);
      expect(guide.answers.start).toBeUndefined();
      first.focus();
    }
    arrow();
    expect(document.activeElement).toBe(second);
    expect(guide.answers.start).toEqual([second.dataset.value]);
  });

  it("takes several answers, and Nobody else alone", async () => {
    show("people");
    await press("Family or friends");
    await press("A care team");
    expect(guide.answers.people).toEqual(["family", "clinic"]);
    await press("Nobody else");
    expect(guide.answers.people).toEqual(["nobody"]);
    await press("School or childcare");
    expect(guide.answers.people).toEqual(["school"]);
  });

  it("leads from the last one to the plan", async () => {
    guide.answer("start", ["nocturne"]);
    show("people");
    await press("Nobody else");
    await press("Continue");
    expect(opened()).toEqual(["map"]);
    expect(guide.mapped).toBe(true);
  });
});

describe("the name", () => {
  it("is asked for another person only, and never gets into the address", async () => {
    show("who");
    await press("Me");
    expect(document.querySelector("input[autocomplete=off][maxlength]")).toBeNull();
    await press("Someone I care for");
    await type("input[maxlength]", "Sam");
    expect(guide.name).toBe("Sam");
    expect(text()).toContain("The name stays in this browser");

    for (const id of guide.questions) {
      show(id);
      await press("Skip");
    }
    expect(opened().length).toBeGreaterThan(5);
    expect(JSON.stringify(vi.mocked(goto).mock.calls)).not.toContain("Sam");
  });
});

describe("a changed answer of a person who has a plan", () => {
  beforeEach(() => {
    guide.answer("glucose", ["dexcom-g7"]);
    guide.answer("hosting", ["hosted"]);
    for (const id of guide.questions) if (!guide.answered(id)) guide.leaveOpen(id);
    guide.reachMap();
    for (const step of guide.plan.chapters[0].steps) guide.finish(step);
  });

  it("is held, says what it affects, and is dropped with the old answer", async () => {
    show("glucose");
    // The region is there before its text, or a screen reader stays silent.
    const said = document.querySelector("[aria-live=polite]:not([data-no-answer])");
    expect(said?.textContent.trim()).toBe("");

    await press("Libre 3 Plus");
    expect(guide.answers.glucose).toEqual(["dexcom-g7"]);
    expect(said?.isConnected).toBe(true);
    expect(said?.textContent).toContain("Get ready");

    await press("Keep my old answer");
    expect(guide.answers.glucose).toEqual(["dexcom-g7"]);
    expect(opened()).toEqual(["map"]);
  });

  it("is used after the person saves it", async () => {
    show("glucose");
    await press("Libre 3 Plus");
    await press("Save this answer");
    expect(guide.answers.glucose).toEqual(["libre3-plus"]);
    expect(opened()).toEqual(["map"]);
  });

  it("holds the name too", async () => {
    show("who");
    await press("Someone I care for");
    await type("input[maxlength]", "Sam");
    expect(guide.name).toBe("");
    expect(guide.answers.who).toBeUndefined();
    await press("Save this answer");
    expect(guide.name).toBe("Sam");
    expect(guide.answers.who).toEqual(["caregiver"]);
  });

  it("can start from a question that was left open", async () => {
    show("people");
    expect(isOff("Save this answer")).toBe(true);
    await press("Leave it open");
    expect(guide.open).toContain("people");
    expect(opened()).toEqual(["map"]);
  });
});
