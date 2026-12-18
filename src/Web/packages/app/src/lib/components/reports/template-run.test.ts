import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";

const calls = vi.hoisted(() => ({
  range: [] as unknown[],
  run: [] as unknown[],
}));

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportRange: (input: unknown) => {
    calls.range.push(input);
    return remoteQuery(
      () => ({
        startDate: "2026-11-19T13:00:00.000Z",
        endDate: "2026-12-03T12:59:59.999Z",
      }),
      { refresh: () => undefined }
    );
  },
}));

vi.mock("#lib/api/generated/customReportTemplateRuns.generated.remote.js", () => ({
  runCustomReportTemplate: (input: unknown) => {
    calls.run.push(input);
    return remoteQuery(() => ({ ran: input }), { refresh: () => undefined });
  },
}));

const { namesRange, readTemplateRun, templateRunArguments } = await import("./template-run");

const WINDOW = { startDate: "2026-11-19T13:00:00.000Z", endDate: "2026-12-03T12:59:59.999Z" };

beforeEach(() => {
  calls.range = [];
  calls.run = [];
});

describe("namesRange", () => {
  it.each([
    ["days", { days: 14 }],
    ["a first day", { from: "2026-11-01" }],
    ["a last day", { to: "2026-11-14" }],
  ])("is true for %s", (_, range) => {
    expect(namesRange(range)).toBe(true);
  });

  it.each([
    ["nothing", {}],
    ["nulls", { days: null, from: null, to: null }],
  ])("is false for %s", (_, range) => {
    expect(namesRange(range)).toBe(false);
  });
});

describe("templateRunArguments", () => {
  it("names the template, the window and the viewer's unit", () => {
    expect(templateRunArguments({ template: "agp", units: "mmol" }, WINDOW)).toEqual({
      id: "agp",
      from: WINDOW.startDate,
      to: WINDOW.endDate,
      units: "mmol",
    });
  });

  it("names no window and no unit when there are none", () => {
    expect(templateRunArguments({ template: "agp" })).toStrictEqual({
      id: "agp",
      from: undefined,
      to: undefined,
      units: undefined,
    });
  });

  it("passes a preset's periods straight through", () => {
    expect(
      templateRunArguments({ template: "comparison", periods: { preset: "last7-prior7" } }, WINDOW)
    ).toEqual({
      id: "comparison",
      from: WINDOW.startDate,
      to: WINDOW.endDate,
      preset: "last7-prior7",
    });
  });

  it("passes period A and period B with their names trimmed, and a blank name as none", () => {
    const args = templateRunArguments({
      template: "comparison",
      units: "mg/dl",
      periods: {
        a: { from: "2026-10-01", to: "2026-10-14", label: " Before " },
        b: { from: "2026-10-15", to: "2026-10-28", label: "" },
      },
    });

    expect(args).toStrictEqual({
      id: "comparison",
      from: undefined,
      to: undefined,
      units: "mg/dl",
      aFrom: "2026-10-01",
      aTo: "2026-10-14",
      aLabel: "Before",
      bFrom: "2026-10-15",
      bTo: "2026-10-28",
      bLabel: undefined,
    });
  });

  it("takes a name of only spaces, or none, as no name", () => {
    const args = templateRunArguments({
      template: "comparison",
      periods: {
        a: { from: "2026-10-01", to: "2026-10-14", label: "   " },
        b: { from: "2026-10-15", to: "2026-10-28", label: null },
      },
    });

    expect(args).toMatchObject({ aLabel: undefined, bLabel: undefined });
  });
});

describe("readTemplateRun", () => {
  it("runs the template over the patient days the page's range resolves to", () => {
    const read = readTemplateRun({ template: "agp", units: "mmol" }, { days: 14 });

    expect(calls.range).toEqual([{ days: 14, defaultDays: undefined }]);
    expect(calls.run).toEqual([
      { id: "agp", from: WINDOW.startDate, to: WINDOW.endDate, units: "mmol" },
    ]);
    expect(read.current).toMatchObject({ dateRange: { from: WINDOW.startDate } });
  });

  it("resolves a range for a page that names none and no periods", () => {
    readTemplateRun({ template: "agp" }, {});

    expect(calls.range).toHaveLength(1);
    expect(calls.run).toEqual([expect.objectContaining({ from: WINDOW.startDate })]);
  });

  it("runs no range when the page names periods and no range", () => {
    readTemplateRun({ template: "comparison", periods: { preset: "last7-prior7" } }, {});

    expect(calls.range).toEqual([]);
    expect(calls.run).toEqual([{ id: "comparison", preset: "last7-prior7" }]);
  });

  it("compares the page's periods over the page's range when it names one", () => {
    readTemplateRun({ template: "comparison", periods: { preset: "last7-prior7" } }, { days: 14 });

    expect(calls.range).toHaveLength(1);
    expect(calls.run).toEqual([
      expect.objectContaining({
        id: "comparison",
        from: WINDOW.startDate,
        to: WINDOW.endDate,
        preset: "last7-prior7",
      }),
    ]);
  });
});
