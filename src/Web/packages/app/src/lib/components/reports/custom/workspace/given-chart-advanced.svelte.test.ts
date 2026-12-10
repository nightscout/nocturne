import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { liveCatalogue } from "./catalogue.fixtures.js";
import GivenChartAdvanced from "./GivenChartAdvanced.svelte";
import { Report } from "./report.svelte.js";
import specs from "./specs.fixture.json";

function open() {
  const report = Report.fromSpec(liveCatalogue, specs["template glucose"])!;
  const block = report.blocks[0];
  if (block.kind !== "given") throw new Error("The glucose template opens as a given chart.");
  return { report, block };
}

describe("a calculated line of a given chart", () => {
  it("takes the first signal until the member chooses another", async () => {
    const { report, block } = open();
    render(GivenChartAdvanced, { report, block });
    await page.getByTestId("block-advanced").click();

    const add = page.getByTestId("add-calculated");
    await expect.element(add.getByLabelText("From")).toHaveTextContent("Delivered basal");
    await expect.element(add.getByRole("button", { name: "Add the line" })).toBeEnabled();
  });

  it("forgets a chosen signal that left the chart, and adds no line until another is chosen", async () => {
    const { report, block } = open();
    render(GivenChartAdvanced, { report, block });
    await page.getByTestId("block-advanced").click();
    const add = page.getByTestId("add-calculated");

    await add.getByLabelText("From").click();
    await page.getByRole("option", { name: "IOB" }).click();
    await expect.element(add.getByLabelText("From")).toHaveTextContent("IOB");

    const iob = report.givenLayers(block).find((l) => l.id === "iob")!;
    expect(report.removeGivenLayer(block, iob)).toBeNull();

    await expect.element(add.getByLabelText("From")).toHaveTextContent("Choose a signal");
    await expect.element(add.getByRole("button", { name: "Add the line" })).toBeDisabled();
    await expect.element(add.getByText("Choose the signal to calculate from first.")).toBeVisible();
  });
});

describe("a goals layer of a given chart", () => {
  function withGoals(
    dataset: Record<string, unknown>,
    bindings: Record<string, unknown> | null
  ) {
    const spec = structuredClone(specs["template glucose"]) as unknown as {
      panels: { tracks: { layers: unknown[] }[] }[];
    };
    spec.panels[0].tracks[0].layers = [
      {
        id: "goals",
        title: null,
        dataset,
        derived: null,
        mark: "steps",
        bindings,
        range: null,
      },
    ];
    const report = Report.fromSpec(
      liveCatalogue,
      spec,
      undefined,
      undefined,
      false
    )!;
    const block = report.blocks[0];
    if (block.kind !== "given")
      throw new Error("A chart of its own layers opens as a given chart.");
    return { report, block };
  }

  it("asks for a fact while it has none", async () => {
    const { report, block } = withGoals({ name: "goals" }, null);
    render(GivenChartAdvanced, { report, block });
    await page.getByTestId("block-advanced").click();

    await expect
      .element(page.getByText("Choose a fact to show its goals."))
      .toBeVisible();
  });

  it("asks for a fact while its fields to draw are an empty list", async () => {
    const { report, block } = withGoals({ name: "goals" }, { y: [] });
    render(GivenChartAdvanced, { report, block });
    await page.getByTestId("block-advanced").click();

    await expect
      .element(page.getByText("Choose a fact to show its goals."))
      .toBeVisible();
  });

  it("asks for nothing once it has a fact or a field of its own", async () => {
    for (const [dataset, bindings] of [
      [
        { name: "goals", fact: { dataset: "glucose_statistics", field: "cv" } },
        null,
      ],
      [{ name: "goals" }, { y: ["cv"] }],
    ] as const) {
      const { report, block } = withGoals(dataset, bindings);
      const { unmount } = render(GivenChartAdvanced, { report, block });
      await page.getByTestId("block-advanced").click();

      await expect.element(page.getByTestId("given-advanced")).toBeVisible();
      await expect
        .element(page.getByText("Choose a fact to show its goals."))
        .not.toBeInTheDocument();
      unmount();
    }
  });
});
