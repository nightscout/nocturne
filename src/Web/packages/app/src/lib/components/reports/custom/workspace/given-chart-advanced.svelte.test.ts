import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import type { CustomReportRunResponse } from "@nocturne/api-client";
import { liveCatalogue } from "./catalogue.fixtures.js";
import GivenBlockView from "./GivenBlockView.svelte";
import GivenChartAdvanced from "./GivenChartAdvanced.svelte";
import { PreviewRunner } from "./preview-runner.svelte.js";
import { Report } from "./report.svelte.js";
import specs from "./specs.fixture.json";

vi.mock("#lib/api/report-image.remote.js", () => ({ drawReportPanelImage: vi.fn() }));

function open() {
  const report = Report.fromSpec(liveCatalogue, specs["template glucose"])!;
  const block = report.blocks[0];
  if (block.kind !== "given") throw new Error("The glucose template opens as a given chart.");
  return { report, block };
}

describe("a calculated line of a given chart", () => {
  it("takes the first signal until the member chooses another", async () => {
    const { report, block } = open();
    await render(GivenChartAdvanced, { report, block });
    await page.getByTestId("block-advanced").click();

    const add = page.getByTestId("add-calculated");
    await expect.element(add.getByLabelText("From")).toMatchTextContent("Delivered basal");
    await expect.element(add.getByRole("button", { name: "Add the line" })).toBeEnabled();
  });

  it("forgets a chosen signal that left the chart, and adds no line until another is chosen", async () => {
    const { report, block } = open();
    await render(GivenChartAdvanced, { report, block });
    await page.getByTestId("block-advanced").click();
    const add = page.getByTestId("add-calculated");

    await add.getByLabelText("From").click();
    await page.getByRole("option", { name: "IOB" }).click();
    await expect.element(add.getByLabelText("From")).toMatchTextContent("IOB");

    const iob = report.givenLayers(block).find((l) => l.id === "iob")!;
    expect(report.removeGivenLayer(block, iob)).toBeNull();

    await expect.element(add.getByLabelText("From")).toMatchTextContent("Choose a signal");
    await expect.element(add.getByRole("button", { name: "Add the line" })).toBeDisabled();
    await expect.element(add.getByText("Choose the signal to calculate from first.")).toBeVisible();
  });
});

describe("a goals layer with no fact", () => {
  it("is refused by the API alone: its message is in the preview, and the builder adds no words of its own", async () => {
    const spec = structuredClone(specs["template glucose"]) as unknown as {
      panels: { tracks: { layers: unknown[] }[] }[];
    };
    spec.panels[0].tracks.length = 1;
    spec.panels[0].tracks[0].layers = [
      {
        id: "goals",
        title: null,
        dataset: { name: "goals" },
        derived: null,
        mark: "steps",
        bindings: null,
        range: null,
      },
    ];
    const report = Report.fromSpec(liveCatalogue, spec, undefined, undefined, false)!;
    const block = report.blocks[0];
    if (block.kind !== "given")
      throw new Error("A chart of its own layers opens as a given chart.");
    const sent: unknown[] = [];
    const runner = new PreviewRunner(async (body) => {
      sent.push(body);
      return {
        spec: body,
        errors: [
          { path: "panels[0].tracks[0].layers[0].dataset.fact", message: "What the API says." },
        ],
      } as CustomReportRunResponse;
    });
    await render(GivenBlockView, { report, block, runner });

    await expect.element(page.getByText("What the API says.")).toBeVisible();
    expect(sent).toHaveLength(1);

    await page.getByTestId("block-advanced").click();
    const layer = page.getByTestId("given-advanced").getByRole("listitem");
    await expect.element(layer.getByLabelText("Name in the legend")).toBeVisible();
    expect(layer.element().textContent).not.toMatch(/fact/i);
  });
});
