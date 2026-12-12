import { GlucoseUnitsPreference } from "@nocturne/api-client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";

const { runCustomReportTemplate, resolveReportRange } = vi.hoisted(() => ({
  runCustomReportTemplate: vi.fn(async (..._args: unknown[]) => ({
    result: { panels: [] },
    spec: {},
    errors: [],
  })),
  resolveReportRange: vi.fn(async (_input: unknown) => ({
    startDate: "2026-11-19T13:00:00.000Z",
    endDate: "2026-12-03T12:59:59.999Z",
    dayCount: 14,
    timeZone: "Pacific/Auckland",
    days: 14,
  })),
}));

let isShareHost = false;

// As SvelteKit runs a query: the input goes through the schema before the handler sees it.
vi.mock("$app/server", () => ({
  query:
    (schema: { parse: (input: unknown) => unknown }, handler: (input: unknown) => unknown) =>
    async (input: unknown) =>
      handler(schema.parse(input)),
  getRequestEvent: () => ({
    locals: {
      ...signInLocals(isShareHost, "/reports/agp"),
      apiClient: { customReportTemplates: { runCustomReportTemplate } },
    },
  }),
}));

vi.mock("#lib/api/report-range.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/api/report-range.js")>()),
  resolveReportRange,
}));

const { getTemplateRun } = await import("./report-template-run.remote");

describe("getTemplateRun", () => {
  beforeEach(() => {
    runCustomReportTemplate.mockClear();
    resolveReportRange.mockClear();
    isShareHost = false;
  });
  afterEach(() => vi.restoreAllMocks());

  it("runs the template over the page's patient days, in the viewer's unit", async () => {
    const run = await getTemplateRun({
      template: "agp",
      days: 14,
      units: GlucoseUnitsPreference.Mmol,
    });

    expect(run).toEqual({ result: { panels: [] }, spec: {}, errors: [] });
    expect(resolveReportRange).toHaveBeenCalledWith({ days: 14 });
    expect(runCustomReportTemplate).toHaveBeenCalledWith(
      "agp",
      undefined,
      "2026-11-19T13:00:00.000Z",
      "2026-12-03T12:59:59.999Z",
      "mmol"
    );
  });

  it("leaves the unit to the API when the page names none", async () => {
    await getTemplateRun({ template: "agp", from: "2026-11-01", to: "2026-11-14" });

    expect(resolveReportRange).toHaveBeenCalledWith({ from: "2026-11-01", to: "2026-11-14" });
    expect(runCustomReportTemplate.mock.calls[0][4]).toBeUndefined();
  });

  it("compares the page's periods and their names, and runs no range when the page names none", async () => {
    await getTemplateRun({
      template: "comparison",
      units: GlucoseUnitsPreference.MgDl,
      periods: {
        a: { from: "2026-10-01", to: "2026-10-14", label: " Before " },
        b: { from: "2026-10-15", to: "2026-10-28", label: "" },
      },
    });

    expect(resolveReportRange).not.toHaveBeenCalled();
    expect(runCustomReportTemplate).toHaveBeenCalledWith(
      "comparison",
      undefined,
      undefined,
      undefined,
      "mg/dl",
      undefined,
      "2026-10-01",
      "2026-10-14",
      "Before",
      "2026-10-15",
      "2026-10-28",
      undefined
    );
  });

  it("compares a preset's periods, over the page's range when it names one", async () => {
    await getTemplateRun({ template: "comparison", days: 14, periods: { preset: "last7-prior7" } });

    expect(resolveReportRange).toHaveBeenCalledWith({ days: 14 });
    expect(runCustomReportTemplate).toHaveBeenCalledWith(
      "comparison",
      undefined,
      "2026-11-19T13:00:00.000Z",
      "2026-12-03T12:59:59.999Z",
      undefined,
      "last7-prior7"
    );
  });

  it.each([
    ["no template", { template: "" }],
    ["a template name longer than the API takes", { template: "x".repeat(65) }],
    ["a unit the API does not know", { units: "furlongs" }],
    [
      "a period that is not a day",
      {
        periods: {
          a: { from: "yesterday", to: "2026-10-14" },
          b: { from: "2026-10-15", to: "2026-10-28" },
        },
      },
    ],
  ])("refuses %s, and runs nothing", async (_, wrong) => {
    await expect(
      getTemplateRun({ template: "agp", days: 14, ...wrong } as Parameters<
        typeof getTemplateRun
      >[0])
    ).rejects.toThrow();
    expect(runCustomReportTemplate).not.toHaveBeenCalled();
  });

  it.each([403, 404, 429])("answers the API's %i with the same status", async (status) => {
    runCustomReportTemplate.mockRejectedValueOnce({ status });

    await expect(getTemplateRun({ template: "agp", days: 14 })).rejects.toMatchObject({ status });
  });

  it("sends an expired session to sign in, returning to the page", async () => {
    runCustomReportTemplate.mockRejectedValueOnce({ status: 401 });

    await expect(getTemplateRun({ template: "agp", days: 14 })).rejects.toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2Freports%2Fagp",
    });
  });

  it("fails on a share host rather than sending the viewer to sign in", async () => {
    isShareHost = true;
    runCustomReportTemplate.mockRejectedValueOnce({ status: 401 });

    const rejection = await getTemplateRun({ template: "agp", days: 14 }).catch(
      (thrown: unknown) => thrown
    );

    expect(rejection).toMatchObject({ status: 401 });
    expect(rejection).not.toHaveProperty("location");
  });

  it("answers any other failure with 500, and logs it", async () => {
    const log = vi.spyOn(console, "error").mockImplementation(() => {});
    runCustomReportTemplate.mockRejectedValueOnce(new Error("socket closed"));

    await expect(getTemplateRun({ template: "agp", days: 14 })).rejects.toMatchObject({
      status: 500,
    });
    expect(log).toHaveBeenCalled();
  });
});
