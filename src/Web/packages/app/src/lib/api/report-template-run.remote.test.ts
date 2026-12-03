import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const { runCustomReportTemplate, resolveReportRange } = vi.hoisted(() => ({
  runCustomReportTemplate: vi.fn(async (..._args: unknown[]) => ({ result: { panels: [] }, spec: {}, errors: [] })),
  resolveReportRange: vi.fn(async (_input: unknown) => ({
    startDate: "2026-11-19T13:00:00.000Z",
    endDate: "2026-12-03T12:59:59.999Z",
    dayCount: 14,
    timeZone: "Pacific/Auckland",
    days: 14,
  })),
}));

// As SvelteKit runs a query: the input goes through the schema before the handler sees it.
vi.mock("$app/server", () => ({
  query:
    (schema: { parse: (input: unknown) => unknown }, handler: (input: unknown) => unknown) =>
    async (input: unknown) =>
      handler(schema.parse(input)),
  getRequestEvent: () => ({ locals: { apiClient: { customReportTemplates: { runCustomReportTemplate } } } }),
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
  });
  afterEach(() => vi.restoreAllMocks());

  it("runs the template over the page's patient days, in the viewer's unit", async () => {
    const run = await getTemplateRun({ template: "agp", days: 14, units: "mmol" });

    expect(run).toEqual({ result: { panels: [] }, spec: {}, errors: [] });
    expect(resolveReportRange).toHaveBeenCalledWith({ days: 14 });
    expect(runCustomReportTemplate).toHaveBeenCalledWith("agp", undefined, "2026-11-19T13:00:00.000Z", "2026-12-03T12:59:59.999Z", "mmol");
  });

  it("leaves the unit to the API when the page names none", async () => {
    await getTemplateRun({ template: "agp", from: "2026-11-01", to: "2026-11-14" });

    expect(resolveReportRange).toHaveBeenCalledWith({ from: "2026-11-01", to: "2026-11-14" });
    expect(runCustomReportTemplate.mock.calls[0][4]).toBeUndefined();
  });

  it.each([
    ["no template", { template: "" }],
    ["a template name longer than the API takes", { template: "x".repeat(65) }],
    ["a unit the API does not know", { units: "furlongs" }],
  ])("refuses %s, and runs nothing", async (_, wrong) => {
    await expect(getTemplateRun({ template: "agp", days: 14, ...wrong } as Parameters<typeof getTemplateRun>[0])).rejects.toThrow();
    expect(runCustomReportTemplate).not.toHaveBeenCalled();
  });

  it.each([401, 403, 404, 429])("answers the API's %i with the same status", async (status) => {
    runCustomReportTemplate.mockRejectedValueOnce({ status });

    await expect(getTemplateRun({ template: "agp", days: 14 })).rejects.toMatchObject({ status });
  });

  it("answers any other failure with 500, and logs it", async () => {
    const log = vi.spyOn(console, "error").mockImplementation(() => {});
    runCustomReportTemplate.mockRejectedValueOnce(new Error("socket closed"));

    await expect(getTemplateRun({ template: "agp", days: 14 })).rejects.toMatchObject({ status: 500 });
    expect(log).toHaveBeenCalled();
  });
});
