import { describe, it, expect } from "vitest";
import { render } from "svelte/server";
import type { UserDisplayPreferences } from "#lib/api/index.js";
import { servedRegionEnergyUnits } from "#lib/test-fixtures/served-region-energy-units.js";
import Harness from "./appearance-ssr-harness.svelte";
import {
  glucoseUnits,
  preferredLanguage,
  resolveLanguage,
  type SupportedLocale,
} from "./appearance-store.svelte";

const mmol: UserDisplayPreferences = { glucoseUnits: "mmol", timeFormat: "24" };

/** Five minutes ago as the narrow relative-time format writes it in `locale`. */
function narrowAgo(locale: string): string {
  return new Intl.RelativeTimeFormat(locale, {
    style: "narrow",
    numeric: "auto",
  }).format(-5, "minute");
}

async function ssr(layers: UserDisplayPreferences[], language?: SupportedLocale): Promise<string> {
  const props = { layers, language, regionEnergyUnits: servedRegionEnergyUnits };
  return (await render(Harness, { props })).body;
}

describe("appearance-store SSR resolution", () => {
  it("keeps A1c names and units isolated between concurrent requests", async () => {
    const [custom, defaults] = await Promise.all([
      ssr([{ a1cName: "A1c", a1cUnits: "mmol/mol" }]),
      ssr([]),
    ]);
    expect(custom).toContain("A1c / eA1c: 53.0 mmol/mol");
    expect(defaults).toContain("HbA1c / eHbA1c: 7.00%");
  });
  it("renders the request's units, not the module default", async () => {
    const body = await ssr([mmol]);

    // The reader renders bg(100), and 100 / MGDL_PER_MMOL (18.0182) is 5.5499…,
    // which formats to one decimal place as 5.5.
    expect(body).toContain("5.5");
    expect(body).toContain("mmol/L");
    expect(body).toContain("3.9–10.0 mmol/L");
    expect(body).not.toContain("mg/dL");
  });

  it("falls back to defaults when the request carries no preferences", async () => {
    const body = await ssr([]);

    expect(body).toContain("100");
    expect(body).toContain("mg/dL");
    expect(body).toContain("70–180 mg/dL");
    expect(body).not.toContain("mmol");
  });

  it("keeps concurrent requests isolated", async () => {
    const [mmolBody, defaultBody] = await Promise.all([ssr([mmol]), ssr([])]);

    expect(mmolBody).toContain("mmol/L");
    expect(defaultBody).toContain("mg/dL");
    expect(defaultBody).not.toContain("mmol");
    // The shared module state is never written to by a server render.
    expect(glucoseUnits.current).toBe("mg/dl");
  });

  it("resolves each field from the highest-precedence layer that defines it", async () => {
    const body = await ssr([{ timeFormat: "24" }, { glucoseUnits: "mmol", timeFormat: "12" }]);

    expect(body).toContain("mmol/L");
    expect(body).toContain(">24<");
  });

  it("renders the energy unit of the request's region format", async () => {
    const [kilojoules, defaults] = await Promise.all([ssr([{ regionFormat: "en-AU" }]), ssr([])]);

    expect(kilojoules).toContain("energy:kJ");
    expect(defaults).toContain("energy:kcal");
  });

  it("renders a guest's own region over the owner's, and the owner's where the guest has none", async () => {
    const owner = { regionFormat: "en-AU", energyUnit: "" };
    const [ownRegion, ownersRegion] = await Promise.all([
      ssr([{ regionFormat: "en-GB" }, owner]),
      ssr([{ timeFormat: "24" }, owner]),
    ]);

    expect(ownRegion).toContain("energy:kcal");
    expect(ownersRegion).toContain("energy:kJ");
  });

  it("renders the unit of the region for a person who follows it, whatever the device cookie holds", async () => {
    const body = await ssr([
      { energyUnit: "", regionFormat: "en-AU" },
      { energyUnit: "kcal" },
    ]);

    expect(body).toContain("energy:kJ");
  });

  it("applies every preference layer's own fields, not just the first layer's", async () => {
    const body = await ssr([{ glucoseUnits: "mmol" }, { timeFormat: "24" }]);

    expect(body).toContain("mmol/L");
    expect(body).toContain(">24<");
  });
});

describe("language SSR resolution", () => {
  it("formats dates and numbers in the request's language, not the module default", async () => {
    const body = await ssr([], "de");

    expect(body).toContain("Do., 31. Dez.");
    expect(body).toContain(narrowAgo("de"));
    expect(body).not.toContain("Thu, Dec 31");
  });

  it("falls back to English when the request carries no language", async () => {
    const body = await ssr([]);

    expect(body).toContain("Thu, Dec 31");
    expect(body).toContain(narrowAgo("en"));
  });

  it("keeps concurrent requests isolated", async () => {
    const [german, fallback] = await Promise.all([ssr([], "de"), ssr([])]);

    expect(german).toContain("Do., 31. Dez.");
    expect(fallback).toContain("Thu, Dec 31");
    // The shared module state is never written to by a server render.
    expect(preferredLanguage.current).toBe("en");
  });

  it("lets a regional format outrank the language for date ordering", async () => {
    const body = await ssr([{ regionFormat: "en-GB" }], "de");

    expect(body).toContain(">en-GB<");
    expect(body).toContain("Thu 31 Dec");
    // The language still shows through as the user's own choice.
    expect(body).toContain(">de<");
  });
});

describe("resolveLanguage", () => {
  it("prefers a saved subject preference over the mirrored cookie", () => {
    expect(resolveLanguage("fr", "de")).toBe("fr");
  });

  it("skips unset and unsupported candidates", () => {
    expect(resolveLanguage(null, "klingon", undefined, "de")).toBe("de");
  });

  it("falls back to English when nothing usable is offered", () => {
    expect(resolveLanguage(null, undefined, "")).toBe("en");
  });
});

it("keeps year color preferences scoped to the SSR request", async () => {
  const first = await ssr([{ yearOverviewColors: { tddBand: [10, 70] } }]);
  const second = await ssr([{ yearOverviewColors: { tddBand: [20, 60] } }]);
  expect(first).toContain("[10,70]");
  expect(second).toContain("[20,60]");
  expect(second).not.toContain("[10,70]");
  expect(await ssr([])).not.toContain("[20,60]");
});
