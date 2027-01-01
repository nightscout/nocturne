import { flushSync } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { close, press, show, text } from "#lib/test-stubs/guide-screen.js";
import { guide } from "./guide.svelte.js";
import OnePage from "./OnePage.svelte";
import PictureStrip from "./PictureStrip.svelte";
import PlanMap from "./PlanMap.svelte";
import { copyFragment, readCopy } from "./plan-copy.js";
import type { Connection } from "./progress.js";
import QuestionScreen from "./QuestionScreen.svelte";
import SetupPicture from "./SetupPicture.svelte";
import type { QuestionId } from "./types.js";

const WAY = ["Libre 3 Plus", "Juggluco", "Omnipod DASH", "AndroidAPS"];
const ANSWERS: Partial<Record<QuestionId, string[]>> = {
  who: ["self"],
  start: ["new"],
  glucose: ["libre3-plus"],
  phone: ["android"],
  app: ["juggluco"],
  insulin: ["pump"],
  pump: ["omnipod-dash"],
  runner: ["aaps"],
  places: ["bed"],
  displays: ["clock"],
  people: ["nobody"],
  more: ["nothing"],
  hosting: ["hosted"],
};
const answer = (more: typeof ANSWERS = {}) => {
  for (const [id, options] of Object.entries({ ...ANSWERS, ...more })) {
    guide.answer(id as QuestionId, options);
  }
};
/** The parts of each large picture on the screen, as a screen reader says them. */
const pictures = () =>
  [...document.querySelectorAll("ul[aria-label='A picture of your setup']")].map((list) =>
    [...list.querySelectorAll("li")].map((row) => row.textContent!.replace(/\s+/g, " ").trim())
  );

beforeEach(() => guide.clear());
afterEach(close);

describe("the picture of a setup with an app between the sensor and the system", () => {
  const expected = [
    "Libre 3 Plus . Sends to Juggluco",
    "Juggluco . Sends to AndroidAPS",
    "Omnipod DASH . Sends to AndroidAPS",
    "AndroidAPS . Sends to Your Nocturne",
    "Your Nocturne . A provider runs it .",
    "Clock . Beside the bed .",
  ];

  it("is the same beside a question, on the plan, on paper and in a copied plan", () => {
    answer();
    const id: QuestionId = "people";
    show(QuestionScreen, { id });
    expect(pictures()).toEqual([expected]);
    guide.reachMap();
    show(PlanMap, {});
    expect(pictures()).toEqual([expected, expected]);
    show(OnePage, {});
    expect(pictures()).toEqual([expected]);
    guide.adopt(readCopy(copyFragment(guide))!);
    show(PlanMap, {});
    expect(pictures()).toEqual([expected, expected]);
  });

  it("has the whole way on a phone too, in pictures and in words", () => {
    answer({
      start: ["nightscout"],
      places: ["bed", "computer"],
      displays: ["clock", "windows-widget"],
    });
    show(PictureStrip, {});
    const strip = document.querySelector("[role=img]")!;
    const label = strip.getAttribute("aria-label")!;
    expect(label).toContain("Libre 3 Plus, then Juggluco, then AndroidAPS, then Nocturne.");
    expect(label).toContain("After Nocturne: Clock, Windows 11 widget.");
    const logos = [...strip.querySelectorAll("img")].map((img) => img.getAttribute("src"));
    for (const logo of ["libre", "juggluco", "omnipod", "aaps"]) {
      expect(
        logos.some((src) => src?.includes(logo)),
        logo
      ).toBe(true);
    }
    expect(WAY).toHaveLength(4);
    // Nightscout and one of the screens have no room.
    expect(strip.textContent).toContain("+1");
  });
});

describe("the lines", () => {
  const rows = () => [...document.querySelectorAll("ul[aria-label='A picture of your setup'] li")];
  /** For each part: is its own branch solid, and the line below it. */
  const solid = () =>
    Object.fromEntries(
      rows().map((row) => {
        const lines = [...row.querySelectorAll(":scope > .border-brand")];
        const isBranch = (line: Element) => line.className.includes("rounded-");
        return [
          row.querySelector(".font-medium")!.textContent!.trim(),
          [lines.some(isBranch), lines.some((line) => !isBranch(line))],
        ];
      })
    );
  const finishAll = () => {
    guide.reachMap();
    for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
  };
  const drawn = () => {
    show(SetupPicture, { status: true });
    return solid();
  };

  it("are dashed before the reading, and solid from the sensor to the last screen after it", () => {
    answer();
    for (const lines of Object.values(drawn())) expect(lines).toEqual([false, false]);
    finishAll();
    const after = drawn();
    for (const name of [...WAY, "Clock"]) expect(after[name], name).toEqual([true, true]);
  });

  it("stay dashed for the sensor that the person did not name", () => {
    answer({ glucose: [], app: [] });
    finishAll();
    const after = drawn();
    expect(after.Glucose).toEqual([false, false]);
    expect(after["Omnipod DASH"]).toEqual([true, true]);
  });

  it("are solid for a pump that sends to its own account", () => {
    answer({ pump: ["tslim-x2"], runner: ["Control-IQ"] });
    finishAll();
    expect(drawn()["t:slim X2"]).toEqual([true, true]);
  });

  it("are solid on the way of the glucose, and the pump has none while nobody said what runs it", () => {
    answer({ glucose: ["guardian-4"], app: ["maker-app"], pump: ["minimed-780g"], runner: [] });
    finishAll();
    expect(guide.glucoseShows).toBe(true);
    const after = drawn();
    expect(after["Guardian 4"]).toEqual([true, true]);
    // Only the line of the sensor goes past it.
    expect(after["MiniMed 780G"]).toEqual([false, true]);
  });

  it("do not join a part that has no way to Nocturne", () => {
    answer({
      glucose: ["dexcom-one-plus"],
      app: ["maker-app"],
      pump: ["equil"],
      runner: ["by-hand"],
    });
    show(SetupPicture, {});
    const lines = () => rows().map((row) => row.querySelectorAll(":scope > .border-dashed").length);
    expect(lines().slice(0, 2)).toEqual([0, 0]);
    // The line starts at the first part that has a way.
    guide.answer("start", ["nightscout"]);
    flushSync();
    expect(lines().slice(0, 3)).toEqual([0, 0, 2]);
    expect(text()).toContain("Only if Nightscout has it");
  });

  it("draw from the sensor to Nocturne", () => {
    answer();
    finishAll();
    const delays: [string, number][] = [];
    const animate = vi.spyOn(Element.prototype, "animate").mockImplementation(function (
      this: Element,
      _,
      options
    ) {
      // Svelte waits with an animation of its own before the one of the line.
      const delay = typeof options === "object" ? Number(options.duration) : 0;
      const name = this.closest("li")?.querySelector(".font-medium")?.textContent?.trim();
      if (this.classList.contains("border-brand")) delays.push([name ?? "", delay]);
      return { cancel() {}, currentTime: 0 } as unknown as Animation;
    });
    const lit: readonly Connection[] = ["aaps", "nocturne", "clock"];
    show(SetupPicture, { lit, sequence: true });
    animate.mockRestore();
    const at = (name: string) => delays.find(([other]) => other === name)![1];
    expect(at("Libre 3 Plus")).toBeLessThan(at("Juggluco"));
    expect(at("Juggluco")).toBeLessThan(at("AndroidAPS"));
    expect(at("AndroidAPS")).toBeLessThan(at("Clock"));
  });
});

it("says on paper what is connected, because the paper has no color", () => {
  answer();
  guide.reachMap();
  for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
  show(OnePage, {});
  expect(pictures()[0][0]).toBe("Libre 3 Plus . Connected . Sends to Juggluco");
});

it("prints no name in the picture when the person hides it", async () => {
  answer({ who: ["caregiver"] });
  guide.call("Zebedee");
  show(OnePage, {});
  expect(pictures()[0].join()).toContain("Zebedee's Nocturne");
  await press("Show the name");
  expect(text()).not.toContain("Zebedee");
});
