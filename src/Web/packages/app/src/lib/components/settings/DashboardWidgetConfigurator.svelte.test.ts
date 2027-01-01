import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { dragOver, startDrag } from "#lib/test-utils/drag.js";
import { markedBy } from "#lib/test-utils/forced-colors.js";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { WidgetId, WidgetPlacement } from "@nocturne/api-client";
import type { TopWidgetId } from "#lib/components/dashboard/widget-registry.js";

const top = (id: string, name: string, renderable = true) => ({
  id,
  name,
  placement: WidgetPlacement.Top,
  renderable,
});

const main = (id: string, name: string, renderable = true) => ({
  id,
  name,
  placement: WidgetPlacement.Main,
  renderable,
});

const CATALOGUE = [
  top(WidgetId.BgDelta, "Current Glucose"),
  top(WidgetId.LastUpdated, "Last Updated"),
  top(WidgetId.ConnectionStatus, "Connection Status"),
  top(WidgetId.Meals, "Recent Meals"),
  top(WidgetId.Trackers, "Trackers"),
  top(WidgetId.TirChart, "Time in Range"),
  top(WidgetId.DailySummary, "Daily Summary"),
  top(WidgetId.Clock, "Clock"),
  top(WidgetId.Tdd, "Total Daily Dose"),
  // Not offerable: a top widget this build has no loader for, a main section,
  // and a top widget the server has marked unrenderable.
  top("Sparklines", "Sparklines"),
  main(WidgetId.GlucoseChart, "Glucose Chart"),
  main(WidgetId.BatteryStatus, "Battery Status", false),
];

// The picker reads `.current` and `.error`; both stay writable so a test can
// stand the query up loaded, degraded or failed.
let current: { definitions: unknown[] } | undefined;
let error: unknown;

vi.mock("#lib/api/generated/metadatas.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getWidgetDefinitions: () => remoteQuery(() => current, { error: () => error }),
  };
});

import DashboardWidgetConfigurator from "./DashboardWidgetConfigurator.svelte";

const OFFERED = [
  "Current Glucose",
  "Last Updated",
  "Connection Status",
  "Recent Meals",
  "Trackers",
  "Time in Range",
  "Daily Summary",
  "Clock",
  "Total Daily Dose",
];

describe("DashboardWidgetConfigurator", () => {
  beforeEach(() => {
    current = { definitions: CATALOGUE };
    error = undefined;
  });

  it("offers the catalogue's top widgets the grid can render, under their catalogue names", async () => {
    await render(DashboardWidgetConfigurator, { props: { value: [] } });

    for (const name of OFFERED) {
      await expect.element(page.getByRole("button", { name })).toBeVisible();
    }
    expect(page.getByRole("button").elements()).toHaveLength(OFFERED.length);
  });

  it("invents no selection of its own", async () => {
    // @ts-expect-error - `value` is required: the top-grid default lives in one
    // place, and it is not here.
    await render(DashboardWidgetConfigurator, { props: {} });

    await expect.element(page.getByText("No widgets selected")).toBeVisible();
    expect(page.getByRole("listitem").elements()).toHaveLength(0);
  });

  it("does not offer a top widget the server marks unrenderable", async () => {
    current = {
      definitions: [top(WidgetId.BgDelta, "Current Glucose"), top(WidgetId.Clock, "Clock", false)],
    };

    await render(DashboardWidgetConfigurator, { props: { value: [] } });

    await expect.element(page.getByRole("button", { name: "Current Glucose" })).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(1);
  });

  it("ignores a stored widget id the grid cannot render", async () => {
    const writes: TopWidgetId[][] = [];
    await render(DashboardWidgetConfigurator, {
      props: {
        value: [WidgetId.BgDelta, WidgetId.GlucoseChart, WidgetId.Tdd],
        onchange: (widgets) => writes.push(widgets),
      },
    });

    expect(page.getByRole("listitem").elements()).toHaveLength(2);
    await expect.element(page.getByText("Glucose Chart", { exact: true })).not.toBeInTheDocument();
    await expect.element(page.getByText("Total Daily Dose", { exact: true })).toBeVisible();

    await page.getByRole("button", { name: "Clock" }).click();

    expect(writes.at(-1)).toEqual([WidgetId.BgDelta, WidgetId.Tdd, WidgetId.Clock]);

    await page.getByRole("button", { name: "Remove Total Daily Dose" }).click();

    expect(writes.at(-1)).toEqual([WidgetId.BgDelta]);
  });

  it("labels an active widget the catalogue does not name with its id", async () => {
    current = { definitions: CATALOGUE.filter((d) => d.id !== WidgetId.Meals) };

    await render(DashboardWidgetConfigurator, {
      props: { value: [WidgetId.Meals] },
    });

    expect(page.getByRole("listitem").elements()).toHaveLength(1);
    await expect.element(page.getByText(WidgetId.Meals, { exact: true })).toBeVisible();
  });

  it("degrades to ids when the catalogue cannot be fetched", async () => {
    current = undefined;
    error = new Error("boom");

    await render(DashboardWidgetConfigurator, {
      props: { value: [WidgetId.BgDelta] },
    });

    await expect.element(page.getByText(/Widget names could not be loaded/)).toBeVisible();
    expect(page.getByRole("listitem").elements()).toHaveLength(1);
    await expect.element(page.getByText(WidgetId.BgDelta, { exact: true })).toBeVisible();
    await expect.element(page.getByRole("button", { name: WidgetId.TirChart })).toBeVisible();
    await expect.element(page.getByText("Time in Range", { exact: true })).not.toBeInTheDocument();
  });

  it.each([
    [[WidgetId.Tdd, WidgetId.BgDelta], true],
    [[WidgetId.BgDelta, WidgetId.Tdd], false],
    [[WidgetId.Tdd], false],
    [[], false],
  ] as [TopWidgetId[], boolean][])(
    "says of %j that it joins the chart: %s",
    async (value, says) => {
      await render(DashboardWidgetConfigurator, { props: { value } });

      await expect.element(page.getByText("Dashboard widgets")).toBeVisible();
      expect(
        page.getByText("In the last place, Current glucose joins the chart.").elements()
      ).toHaveLength(says ? 1 : 0);
    }
  );

  it("marks the widget a dragged one lands on, with forced colors", async () => {
    await render(DashboardWidgetConfigurator, {
      value: [WidgetId.BgDelta, WidgetId.Meals, WidgetId.Trackers],
    });
    await expect.element(page.getByRole("listitem").first()).toBeVisible();
    const [first, , third] = page.getByRole("listitem").elements();

    await startDrag(first);
    expect(await markedBy(third, () => dragOver(third))).toBeGreaterThan(1);
  });
});
