import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import PairedGlucoseScatter from "./PairedGlucoseScatter.svelte";

const pairs = [
  { mgdlA: 120, mgdlB: 118 },
  { mgdlA: 90, mgdlB: 101 },
  { mgdlA: 240, mgdlB: 230 },
];

describe("PairedGlucoseScatter", () => {
  it("draws every pair as one subpath of a single mark", async () => {
    await render(PairedGlucoseScatter, { props: { pairs, nameA: "Sensor A", nameB: "Sensor B" } });

    const points = page.getByTestId("paired-points");
    await expect.element(points).toBeInTheDocument();

    const d = (await points.element()).getAttribute("d") ?? "";
    expect(d.match(/M/g)?.length).toBe(pairs.length);
    expect(getComputedStyle(await points.element()).stroke).toBe("none");
  });

  it("labels each axis with its device", async () => {
    await render(PairedGlucoseScatter, { props: { pairs, nameA: "Sensor A", nameB: "Sensor B" } });

    await expect.element(page.getByText(/Vertical: Sensor A/)).toBeVisible();
    await expect.element(page.getByText(/Horizontal: Sensor B/)).toBeVisible();
  });

  it("draws no subpaths when there are no pairs", async () => {
    await render(PairedGlucoseScatter, {
      props: { pairs: [], nameA: "Sensor A", nameB: "Sensor B" },
    });

    const d = (await page.getByTestId("paired-points").element()).getAttribute("d") ?? "";
    expect(d).toBe("");
  });
});

describe("PairedGlucoseScatter summary", () => {
  it("counts a single pair in the singular", async () => {
    await render(PairedGlucoseScatter, {
      props: { pairs: pairs.slice(0, 1), nameA: "Sensor A", nameB: "Sensor B" },
    });

    await expect
      .element(page.getByTestId("chart-summary"))
      .toMatchTextContent(/^\s*Scatter plot of 1 paired reading: /);
  });

  it("says what the plot compares and how many pairs it draws", async () => {
    await render(PairedGlucoseScatter, { props: { pairs, nameA: "Sensor A", nameB: "Sensor B" } });

    await expect
      .element(page.getByTestId("chart-summary"))
      .toMatchTextContent(
        "Scatter plot of 3 paired readings: Sensor A on the vertical axis against Sensor B on the horizontal axis, with a line where they agree."
      );
  });
});
