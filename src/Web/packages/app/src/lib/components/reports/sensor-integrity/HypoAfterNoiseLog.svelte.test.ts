import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { expect, it } from "vitest";
import { SensorRangeSide } from "#lib/api/index.js";
import HypoAfterNoiseLog from "./HypoAfterNoiseLog.svelte";

it.each([
  [SensorRangeSide.Below, "LOW"],
  [undefined, "39 mg/dL"],
])("reads a lowest reading with the side %s as %s", async (nadirOutsideSensorRange, text) => {
  await render(HypoAfterNoiseLog, {
    props: {
      events: [{ event: { nadirMgdl: 39, timeToNadirHours: 1 }, nadirOutsideSensorRange }],
    },
  });

  await expect.element(page.getByRole("cell", { name: text, exact: true })).toBeVisible();
});
