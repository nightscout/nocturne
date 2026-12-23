import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { CustomReportRunResponse } from "@nocturne/api-client";
import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { runCustomReportTemplate } from "#lib/api/generated/customReportTemplateRuns.generated.remote.js";
import { getReportRange } from "#lib/api/reports.remote.js";
import { glucoseChartPanel } from "#lib/server/report-image/report-image.fixtures.js";
import TemplateChart from "./TemplateChart.svelte";

vi.mock("#lib/api/generated/customReportTemplateRuns.generated.remote.js", () => ({
  runCustomReportTemplate: vi.fn(),
}));
vi.mock("#lib/api/reports.remote.js", () => ({ getReportRange: vi.fn() }));

const WINDOW = { startDate: "2026-11-19T13:00:00.000Z", endDate: "2026-12-03T12:59:59.999Z" };

function runOf(
  result: unknown,
  errors: CustomReportRunResponse["errors"] = []
): CustomReportRunResponse {
  return { result, spec: { version: 1 }, errors } as unknown as CustomReportRunResponse;
}

const report = {
  spec: { version: 1, title: "Ambulatory glucose profile, last 14 days" },
  units: "mg/dl",
  summary: "",
  warnings: [],
  panels: [
    {
      ...glucoseChartPanel,
      id: "profile",
      title: "Glucose pattern over the day",
      sentence: "The median sits in range all day.",
    },
    { ...glucoseChartPanel, id: "ranges", title: "Time in each glucose range" },
  ],
};

function answer(run: CustomReportRunResponse) {
  vi.mocked(runCustomReportTemplate).mockImplementation((() =>
    remoteQuery(() => run)) as unknown as typeof runCustomReportTemplate);
}

function refuse(error: unknown) {
  vi.mocked(runCustomReportTemplate).mockImplementation((() =>
    remoteQueryError(error)) as unknown as typeof runCustomReportTemplate);
}

beforeEach(() => {
  vi.mocked(runCustomReportTemplate).mockReset();
  vi.mocked(getReportRange).mockReset();
  vi.mocked(getReportRange).mockImplementation((() =>
    remoteQuery(() => WINDOW)) as unknown as typeof getReportRange);
});

describe("a template's chart in a report page", () => {
  it("draws only the panels the page names, without the report's or the panel's words", async () => {
    answer(runOf(report));
    await render(TemplateChart, {
      props: { template: "agp", panels: ["profile"], range: { days: 14 } },
    });

    await expect.element(page.getByTestId("report-layered-chart")).toBeInTheDocument();
    expect(document.querySelectorAll('[data-testid="report-panel"]')).toHaveLength(1);
    const text = page.getByTestId("template-chart").element().textContent;
    for (const words of [
      "Ambulatory glucose profile",
      "Glucose pattern over the day",
      "Time in each glucose range",
      "The median sits in range",
    ])
      expect(text).not.toContain(words);
  });

  it("names what the run could not take", async () => {
    answer(runOf(null, [{ path: "units", message: "Send units as mg/dl or mmol." }]));
    await render(TemplateChart, {
      props: { template: "agp", panels: ["profile"], range: { days: 14 } },
    });

    await expect.element(page.getByText("Send units as mg/dl or mmol.")).toBeInTheDocument();
  });

  it("runs the template over the page's patient days", async () => {
    answer(runOf(report));
    await render(TemplateChart, {
      props: { template: "agp", panels: ["profile"], range: { days: 14 } },
    });

    await expect.element(page.getByTestId("report-layered-chart")).toBeInTheDocument();
    expect(getReportRange).toHaveBeenCalledWith({ days: 14 });
    expect(runCustomReportTemplate).toHaveBeenCalledWith({
      id: "agp",
      from: WINDOW.startDate,
      to: WINDOW.endDate,
      units: "mg/dl",
    });
  });

  it("runs no range for a page that names periods and no range", async () => {
    answer(runOf(report));
    await render(TemplateChart, {
      props: {
        template: "comparison",
        panels: ["profile"],
        periods: { preset: "last7-prior7" },
      },
    });

    await expect.element(page.getByTestId("report-layered-chart")).toBeInTheDocument();
    expect(getReportRange).not.toHaveBeenCalled();
    expect(runCustomReportTemplate).toHaveBeenCalledWith({
      id: "comparison",
      units: "mg/dl",
      preset: "last7-prior7",
    });
  });

  it.each([
    [403, "Could not get the chart. Try again."],
    [404, "That item no longer exists. Refresh the page to see what is there now."],
    [429, "Too many attempts. Wait a few minutes and try again."],
  ])("says what a %i from the run means, and the page around it stays", async (status, message) => {
    refuse({ status, body: { message: "worded by the server" } });
    await render(TemplateChart, {
      props: { template: "agp", panels: ["profile"], range: { days: 14 } },
    });

    await expect.element(page.getByRole("alert")).toMatchTextContent(message);
  });

  it("shows the server's own words for a run that failed", async () => {
    refuse({ status: 500, body: { message: "Failed to run custom report template" } });
    await render(TemplateChart, {
      props: { template: "agp", panels: ["profile"], range: { days: 14 } },
    });

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("Failed to run custom report template");
  });
});
