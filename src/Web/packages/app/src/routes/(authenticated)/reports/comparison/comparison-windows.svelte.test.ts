import { render } from "vitest-browser-svelte";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

type Window = { from: string; to: string };

const requested: Window[] = [];
const urlParams: Record<string, unknown> = { update: vi.fn() };

vi.mock("#lib/api/generated/metadatas.generated.remote.js", () => ({
  getV4ApiLimits: () => ({ current: { maxDateSpanDays: 366 } }),
}));

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportsToday: () => remoteQuery(() => "2000-01-02"),
}));

vi.mock("#lib/api/report-template-run.remote.js", () => ({
  getTemplateRun: (input: { periods: { a: Window; b: Window } }) => {
    requested.push(
      { from: input.periods.a.from, to: input.periods.a.to },
      { from: input.periods.b.from, to: input.periods.b.to }
    );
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
    render(ComparisonPage);
    await vi.waitFor(() => expect(requested.length).toBeGreaterThan(0));
    expect(windows()).toEqual([
      { from: "1999-12-06", to: "1999-12-19" },
      { from: "1999-12-20", to: "2000-01-02" },
    ]);
  });

  it("put the month presets on the patient's months", async () => {
    urlParams.preset = "thisMonth-lastMonth";
    render(ComparisonPage);
    await vi.waitFor(() => expect(requested.length).toBeGreaterThan(0));
    expect(windows()).toEqual([
      { from: "1999-12-01", to: "1999-12-31" },
      { from: "2000-01-01", to: "2000-01-02" },
    ]);
  });
});
