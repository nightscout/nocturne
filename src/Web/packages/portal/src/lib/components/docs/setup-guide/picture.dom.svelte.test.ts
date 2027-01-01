import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { close, press, show, text } from "#lib/test-stubs/guide-screen.js";
import { guide } from "./guide.svelte.js";
import OnePage from "./OnePage.svelte";
import PictureStrip from "./PictureStrip.svelte";
import PlanMap from "./PlanMap.svelte";
import { copyFragment, readCopy } from "./plan-copy.js";
import QuestionScreen from "./QuestionScreen.svelte";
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
    "Libre 3 Plus Sends to Juggluco",
    "Juggluco Sends to AndroidAPS",
    "Omnipod DASH Sends to AndroidAPS",
    "AndroidAPS Sends to Your Nocturne",
    "Your Nocturne A provider runs it",
    "Clock Beside the bed",
  ];

  it("is the same beside a question, on the plan, on paper and in a copied plan", () => {
    answer();
    show(QuestionScreen, { id: "people" });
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

it("prints no name in the picture when the person hides it", async () => {
  answer({ who: ["caregiver"] });
  guide.call("Zebedee");
  show(OnePage, {});
  expect(pictures()[0].join()).toContain("Zebedee's Nocturne");
  await press("Show the name");
  expect(text()).not.toContain("Zebedee");
});
