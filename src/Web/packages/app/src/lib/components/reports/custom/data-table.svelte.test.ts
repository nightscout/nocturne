import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { DataTable } from "@nocturne/charts";
import { readReport } from "@nocturne/charts/core";

const { panels } = readReport({
  spec: { version: 1 },
  units: "mg/dl",
  summary: "",
  panels: [
    {
      id: "readings",
      kind: "table",
      status: "ok",
      window: { from: 0, to: 1 },
      summary: "",
      fields: [
        {
          name: "glucose",
          label: "Glucose",
          kind: "number",
          unit: "mg/dL",
          wordField: "sensorRange",
        },
      ],
      rows: [{ glucose: 401, sensorRange: "HIGH" }, { glucose: 180 }],
    },
  ],
})!;

describe("a report table", () => {
  it.each([undefined, vi.fn()])(
    "says a row's word in place of the number, in no column of its own",
    async (onselect) => {
      await render(DataTable, {
        panel: panels[0],
        format: { locale: "en-GB", hour12: false, timeZone: "UTC" },
        onselect,
      });

      await expect.element(page.getByText("HIGH", { exact: true })).toBeVisible();
      expect([...document.querySelectorAll("td")].map((c) => c.textContent)).toEqual([
        "HIGH",
        "180",
      ]);
    }
  );
});
