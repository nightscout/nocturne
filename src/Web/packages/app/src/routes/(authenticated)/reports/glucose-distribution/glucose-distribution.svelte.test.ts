import { contextQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { beforeEach, expect, it, vi } from "vitest";
import type { GlycemicVariability } from "@nocturne/api-client";
import { applyPreferences } from "#lib/stores/appearance-store.svelte.js";

const report = vi.hoisted(() => ({ variability: {} as GlycemicVariability }));

vi.mock("runed/kit", () => ({ useSearchParams: () => ({ tightRange: null }) }));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getRangeAnalytics: vi.fn(),
}));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ dateRangeInput: {} }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  contextResource: () =>
    contextQuery(() => ({
      analysis: {
        basicStats: { count: 2, mean: 154, median: 154, standardDeviation: 20 },
        glycemicVariability: report.variability,
        timeInRange: { percentages: { target: 100 } },
      },
    })),
}));

import GlucoseDistribution from "./+page.svelte";

const figure = (container: HTMLElement, name: string) =>
  [...container.querySelectorAll("span")]
    .find((label) => label.textContent === name)
    ?.nextElementSibling?.textContent?.trim();

beforeEach(() => {
  applyPreferences({ glucoseUnits: "mg/dl" });
});

it("says that a variability figure has no estimate when the API could not calculate it", async () => {
  report.variability = { coefficientOfVariation: 13 };
  const { container } = await render(GlucoseDistribution);

  for (const name of ["GVI", "PGS", "Mean total daily change", "Time in fluctuation"])
    expect(figure(container, name), name).toBe("No estimate");
});

it("shows a calculated figure, also when it is 0", async () => {
  report.variability = {
    glycemicVariabilityIndex: 1,
    patientGlycemicStatus: 0,
    meanTotalDailyChange: 640,
    timeInFluctuation: 0,
  };
  const { container } = await render(GlucoseDistribution);

  expect(figure(container, "GVI")).toBe("1.00");
  expect(figure(container, "PGS")).toBe("0.0");
  expect(figure(container, "Mean total daily change")).toBe("640 mg/dL");
  expect(figure(container, "Time in fluctuation")).toBe("0.0%");
});
