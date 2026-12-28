import { render } from "vitest-browser-svelte";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

type Window = { from: string; to: string };

const requested: Window[] = [];
const urlParams: Record<string, unknown> = { update: vi.fn() };

vi.mock("#lib/api/generated/metadatas.generated.remote.js", () => ({
  getV4ApiLimits: () => remoteQuery(() => ({ maxDateSpanDays: 366 })),
}));

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportsToday: () => remoteQuery(() => "2000-01-02"),
  getReportRange: vi.fn(),
}));

vi.mock("#lib/api/generated/customReportTemplateRuns.generated.remote.js", () => ({
  runCustomReportTemplate: (input: { aFrom: string; aTo: string; bFrom: string; bTo: string }) => {
    requested.push({ from: input.aFrom, to: input.aTo }, { from: input.bFrom, to: input.bTo });
    return remoteQuery(() => ({ spec: { version: 1 }, errors: [], result: null }));
  },
}));

vi.mock("runed/kit", () => ({ useSearchParams: () => urlParams }));

import ComparisonPage from "./+page.svelte";

function windows(): Window[] {
  return [...new Map(requested.map((w) => [`${w.from}/${w.to}`, w])).values()];
}

describe("comparison preset windows", () => {
  beforeEach(() => {
    requested.length = 0;
    for (const key of ["preset", "aFrom", "aTo", "aLabel", "bFrom", "bTo", "bLabel"])
      urlParams[key] = null;
  });

  it("run to the patient's today, not the browser's", async () => {
    urlParams.preset = "last14-prior14";
    await render(ComparisonPage);
    await vi.waitFor(() => expect(requested.length).toBeGreaterThan(0));
    expect(windows()).toEqual([
      { from: "1999-12-06", to: "1999-12-19" },
      { from: "1999-12-20", to: "2000-01-02" },
    ]);
  });

  it("put the month presets on the patient's months", async () => {
    urlParams.preset = "thisMonth-lastMonth";
    await render(ComparisonPage);
    await vi.waitFor(() => expect(requested.length).toBeGreaterThan(0));
    expect(windows()).toEqual([
      { from: "1999-12-01", to: "1999-12-31" },
      { from: "2000-01-01", to: "2000-01-02" },
    ]);
  });
});
