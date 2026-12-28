import { describe, expect, it } from "vitest";
import { WrappedLandmark, WrappedRoute } from "@nocturne/api-client";
import { VESSELS } from "../formations/odd-formations.js";
import { landmarkWords, routeWords, vesselLine, vesselName } from "./names.svelte.js";

/** An id that only a newer API knows. */
const NEWER: string = "SomethingNew";

describe("a vessel", () => {
  it.each([
    ["teaspoon", "Teaspoon", "a teaspoon"],
    ["tablespoon", "Tablespoon", "a tablespoon"],
    ["espressoCup", "Espresso cup", "an espresso cup"],
    ["teacup", "Teacup", "a teacup"],
    ["mug", "Mug", "a mug"],
    ["teapot", "Teapot", "a teapot"],
    ["kettle", "Kettle", "a kettle"],
    ["bucket", "Bucket", "a bucket"],
  ] as const)("%s has a label and a sentence for each fill", (id, label, words) => {
    expect(vesselName(id)).toBe(label);
    expect(vesselLine(id, 40, false)).toBe(`That fills about 40% of ${words}.`);
    expect(vesselLine(id, 100, false)).toBe(`That fills ${words}.`);
  });

  it("overflows only as the largest, the bucket", () => {
    expect(vesselLine("bucket", 100, true)).toBe("That is more than a bucket holds.");
  });

  it("has its own sentence, whichever it is", () => {
    const lines = VESSELS.map(({ id }) => vesselLine(id, 40, false));
    expect(new Set(lines).size).toBe(VESSELS.length);
  });
});

describe("a landmark", () => {
  it.each([
    [WrappedLandmark.BasketballHoop, "Basketball hoop", "a basketball hoop"],
    [WrappedLandmark.LondonBus, "London bus", "a London bus"],
    [WrappedLandmark.Giraffe, "Giraffe", "a giraffe"],
    [WrappedLandmark.ChristTheRedeemer, "Christ the Redeemer", "Christ the Redeemer"],
    [WrappedLandmark.NiagaraFalls, "Niagara Falls", "Niagara Falls"],
    [WrappedLandmark.LeaningTowerOfPisa, "Leaning Tower of Pisa", "the Leaning Tower of Pisa"],
    [WrappedLandmark.TajMahal, "Taj Mahal", "the Taj Mahal"],
    [WrappedLandmark.StatueOfLiberty, "Statue of Liberty", "the Statue of Liberty"],
    [WrappedLandmark.BigBen, "Big Ben", "Big Ben"],
    [WrappedLandmark.SydneyHarbourBridge, "Sydney Harbour Bridge", "the Sydney Harbour Bridge"],
    [WrappedLandmark.GreatPyramid, "Great Pyramid of Giza", "the Great Pyramid of Giza"],
    [WrappedLandmark.WashingtonMonument, "Washington Monument", "the Washington Monument"],
    [WrappedLandmark.EiffelTower, "Eiffel Tower", "the Eiffel Tower"],
    [WrappedLandmark.EmpireStateBuilding, "Empire State Building", "the Empire State Building"],
    [WrappedLandmark.BurjKhalifa, "Burj Khalifa", "the Burj Khalifa"],
  ])("%s has a label and a sentence", (id, name, words) => {
    expect(landmarkWords(id)).toEqual({ name, line: `That is taller than ${words}.` });
  });

  it("has its own words, whichever it is", () => {
    const lines = Object.values(WrappedLandmark).map((id) => landmarkWords(id)?.line);
    expect(new Set(lines).size).toBe(lines.length);
  });

  it("gets no comparison when it is missing or only a newer API knows it", () => {
    expect(landmarkWords(undefined)).toBeUndefined();
    expect(landmarkWords(NEWER as WrappedLandmark)).toBeUndefined();
  });
});

describe("a route", () => {
  it.each([
    [WrappedRoute.Marathon, "a marathon"],
    [WrappedRoute.CaminoFrances, "the Camino Francés"],
    [WrappedRoute.AppalachianTrail, "the Appalachian Trail"],
    [WrappedRoute.ShikokuPilgrimage, "the Shikoku pilgrimage"],
    [WrappedRoute.ParisToRome, "the distance from Paris to Rome"],
  ])("%s is compared with the distance walked", (id, words) => {
    expect(routeWords(id, 2300, 1420).line).toBe(
      `That is about 2,300 km, more than ${words} (1,420 km).`
    );
  });

  it("gives the ends of a trail that goes from one place to another", () => {
    expect(routeWords(WrappedRoute.CaminoFrances, 800, 780)).toMatchObject({
      from: "Saint-Jean",
      to: "Santiago",
    });
    expect(routeWords(WrappedRoute.Marathon, 50, 42)).not.toHaveProperty("from");
  });

  it("has its own words, whichever it is", () => {
    const lines = Object.values(WrappedRoute).map((id) => routeWords(id, 2, 1).line);
    expect(new Set(lines).size).toBe(lines.length);
  });

  it("gives the distance alone when it is missing or only a newer API knows it", () => {
    expect(routeWords(undefined, 2300, 1420)).toEqual({ line: "That is about 2,300 km." });
    expect(routeWords(NEWER as WrappedRoute, 2300, 1420)).toEqual({
      line: "That is about 2,300 km.",
    });
  });
});
