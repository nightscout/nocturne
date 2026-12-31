import { describe, expect, it } from "vitest";
import { MAX_PLAN_LENGTH, PLAN_PRODUCT_IDS, planFragment, readPlanFragment } from "./setup-plan.js";

describe("the link of a plan", () => {
  it("brings back what it was made from, once each and in the order of the list", () => {
    expect(planFragment(["loop", "dexcom", "loop"])).toBe("#plan=loop.dexcom");
    expect(readPlanFragment("#plan=loop.dexcom.loop")).toEqual(["dexcom", "loop"]);
  });

  it("has room for every product", () => {
    const fragment = planFragment(PLAN_PRODUCT_IDS);

    expect(fragment.length).toBeLessThan(MAX_PLAN_LENGTH);
    expect(readPlanFragment(fragment)).toEqual(PLAN_PRODUCT_IDS);
  });

  it("can hold each id: none has the separator, or a character that a browser encodes", () => {
    for (const id of PLAN_PRODUCT_IDS) expect(id).toMatch(/^[a-z0-9-]+$/);
    expect(new Set(PLAN_PRODUCT_IDS).size).toBe(PLAN_PRODUCT_IDS.length);
  });

  it.each([
    ["an unknown id", "#plan=dexcom.new-pump", ["dexcom"]],
    ["markup", "#plan=<img src=x onerror=alert(1)>.loop", ["loop"]],
    ["an encoded id", "#plan=%64excom.loop", ["loop"]],
    ["another case", "#plan=DEXCOM", []],
    ["a name that every object has", "#plan=constructor.__proto__.toString", []],
    ["a unit, a therapy setting and an alert level", "#plan=mmol.basal:1.2.low=70", []],
    ["more parameters", "#plan=dexcom&units=mmol", []],
    ["nothing", "#plan=", []],
  ])("ignores %s", (_what, hash, ids) => {
    expect(readPlanFragment(hash)).toEqual(ids);
  });

  it("takes nothing from a plan that is too long", () => {
    const filler = (length: number) => `#plan=dexcom.${"x".repeat(length - "dexcom.".length)}`;

    expect(readPlanFragment(filler(MAX_PLAN_LENGTH))).toEqual(["dexcom"]);
    expect(readPlanFragment(filler(MAX_PLAN_LENGTH + 1))).toEqual([]);
  });

  it.each(["", "#", "#top", "#planned=dexcom", "#x&plan=dexcom"])("is not in %j", (hash) => {
    expect(readPlanFragment(hash)).toBeNull();
  });
});
