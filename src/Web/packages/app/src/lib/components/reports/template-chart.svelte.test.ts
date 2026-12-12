import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { CustomReportRunResponse } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { getTemplateRun } from "#lib/api/report-template-run.remote.js";
import { glucoseChartPanel } from "#lib/server/report-image/report-image.fixtures.js";
import TemplateChart from "./TemplateChart.svelte";

vi.mock("#lib/api/report-template-run.remote.js", () => ({ getTemplateRun: vi.fn() }));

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
  vi.mocked(getTemplateRun).mockImplementation((() =>
    remoteQuery(() => run)) as unknown as typeof getTemplateRun);
}

beforeEach(() => vi.mocked(getTemplateRun).mockReset());

describe("a template's chart in a report page", () => {
  it("draws only the panels the page names, without the report's or the panel's words", async () => {
    answer(runOf(report));
    render(TemplateChart, { props: { template: "agp", panels: ["profile"], range: { days: 14 } } });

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
    render(TemplateChart, { props: { template: "agp", panels: ["profile"], range: { days: 14 } } });

    await expect.element(page.getByText("Send units as mg/dl or mmol.")).toBeInTheDocument();
  });
});
