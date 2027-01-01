import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { page as pageState } from "$app/state";
import { describe, it, expect, vi, afterEach, beforeEach } from "vitest";

vi.mock("#lib/api/chart-data.remote.js", async () => {
  const { emptyChartDataQuery } = await import("#lib/test-stubs/empty-chart-data.js");
  return { getChartData: vi.fn(() => emptyChartDataQuery()) };
});
const lookup = vi.hoisted(() => vi.fn());
const readEntries = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/entries.remote.js", () => ({ getEntryById: lookup, getEntries: readEntries }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() => remoteQuery(() => ({ available: false }))),
}));

import {
  BasalDeliveryOrigin,
  DeviceEventType,
  Direction,
  GlucoseUnit,
  MealPeriod,
} from "#lib/api/index.js";
import {
  colorTheme,
  glucoseChartLookback,
  glucoseUnits,
} from "#lib/stores/appearance-store.svelte.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { setDefaultFont } from "#lib/test-utils/default-font.js";
import Harness from "./DeferredPlotHarness.test.svelte";
import { parsePlotSize, PLOT_SIZE_COOKIE } from "./plot-size.js";

const mayWrite = () => {
  pageState.data = { effectivePermissions: ["treatments.readwrite"] };
};
afterEach(() => {
  pageState.data = {};
});

describe("GlucoseChartCard access", () => {
  const button = (name: string) => page.getByRole("button", { name, exact: true });

  it("names the insulin and carbs left out, and offers no button for them", async () => {
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        withheldCategories: ["treatments.read", "devices.read", "sleep.read"],
        onready: () => {},
      },
    });

    await expect
      .element(page.getByText("Not available with your access: Insulin, Carbs", { exact: true }))
      .toBeVisible();
    for (const name of ["Basal", "IOB", "COB", "Bolus", "Carbs"])
      await expect.element(button(name)).not.toBeInTheDocument();
  });

  it("names nothing else, and keeps the buttons that have data", async () => {
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        withheldCategories: ["devices.read", "sleep.read", "therapy.read"],
        onready: () => {},
      },
    });

    await expect.element(button("IOB")).toBeVisible();
    await expect.element(page.getByText(/Not available/)).not.toBeInTheDocument();
  });
});

describe("GlucoseChartCard gutters", () => {
  afterEach(async () => {
    await setDefaultFont(16);
    document.cookie = `${PLOT_SIZE_COOKIE}=; Path=/; Max-Age=0`;
  });

  it.each([
    [16, false],
    [24, true],
  ])(
    "narrow with the rest of the card, with a default font of %i px: %s",
    async (font, compact) => {
      await setDefaultFont(font);
      await page.viewport(1280, 900);
      await render(Harness, {
        props: { initiallyDeferred: false, recordsPlotSize: true, onready: () => {} },
      });

      const recorded = () =>
        parsePlotSize(document.cookie.match(new RegExp(`${PLOT_SIZE_COOKIE}=([^;]+)`))?.[1]);
      await expect.poll(recorded).toMatchObject({ compact });
      const plot = page.getByTestId("glucose-plot").element();
      const card = plot.closest('[class*="@container/chart-card"]')!;
      const wideRule = [...card.querySelectorAll('[class*="@2xl/chart-card:p-2"]')][0]!;
      expect(getComputedStyle(wideRule).paddingBottom !== "0px").toBe(!compact);
    }
  );
});

describe("GlucoseChartCard inspection dialogs", () => {
  it("loads the glucose inspection dialog when a glucose point is first clicked", async () => {
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        glucoseData: [
          { time: Date.now() - 10 * 60 * 1000, sgv: 110, direction: Direction.SingleUp },
          { time: Date.now() - 5 * 60 * 1000, sgv: 120, direction: Direction.SingleUp },
        ],
        onready: () => {},
      },
    });

    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());

    const dialog = page.getByRole("dialog");
    expect(dialog.elements()).toHaveLength(0);

    // The harness's readings sit at the right edge of the window; hovering there highlights the latest.
    const box = plot.element().getBoundingClientRect();
    await userEvent.hover(plot, { position: { x: box.width - 60, y: box.height / 2 } });
    const point = await vi.waitFor(() => {
      const circle = plot.element().querySelector<SVGCircleElement>(".lc-highlight-point");
      expect(circle).not.toBeNull();
      return circle!;
    });
    await userEvent.click(point);

    await expect.element(dialog).toBeVisible();
    await expect.element(dialog.getByText("120")).toBeVisible();
    await expect.element(dialog.getByText("rising", { exact: true })).toBeVisible();
  });

  describe("a click on the marker of a long-acting injection", () => {
    beforeEach(mayWrite);

    const mills = Date.now() - 60 * 60 * 1000;
    const meal = { mills, correlationId: "meal" };

    async function clickMarker(
      bolusMarkers: { time: number; insulin: number; treatmentId: string; recordId: string }[]
    ) {
      await render(Harness, {
        props: {
          initiallyDeferred: false,
          basalInjectionMarkers: [{ id: "i1", time: mills, units: 18 }],
          bolusMarkers,
          onready: () => {},
          onstore: (store) => {
            store.boluses = [{ id: "b1", insulin: 4, ...meal }];
            store.basalInjections = [{ id: "i1", units: 18, ...meal }];
          },
        },
      });
      await page.getByText("18.0U", { exact: true }).click();
    }

    it("opens it with the rest of its meal", async () => {
      await clickMarker([]);

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByLabelText("Units (U)")).toHaveValue(18);
      await expect.element(dialog.getByLabelText("Insulin (U)")).toHaveValue(4);
    });

    it("lists it beside the bolus recorded at its time", async () => {
      await clickMarker([{ time: mills, insulin: 4, treatmentId: "legacy", recordId: "b1" }]);

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByRole("button", { name: /Long-acting/ })).toBeVisible();
      await expect.element(dialog.getByRole("button", { name: /Insulin/ })).toBeVisible();
    });
  });

  describe("a click on a marker by a person who may only read", () => {
    const mills = Date.now() - 60 * 60 * 1000;
    const meal = { mills, correlationId: "meal" };
    const injection = { id: "i1", units: 18, dataSource: "a-pen", ...meal };
    const bolus = { id: "b1", insulin: 4, ...meal };

    async function clickMarker(name: string, props: object) {
      pageState.data = { effectivePermissions: ["treatments.read"] };
      await render(Harness, {
        props: {
          initiallyDeferred: false,
          onready: () => {},
          onstore: (store: RealtimeStore) => {
            store.boluses = [bolus];
            store.basalInjections = [injection];
          },
          ...props,
        },
      });
      await page.getByText(name, { exact: true }).click();
      return page.getByRole("dialog");
    }

    it("opens the details of an injection, with the rest of its meal and no Edit button", async () => {
      const dialog = await clickMarker("18.0U", {
        basalInjectionMarkers: [{ id: "i1", time: mills, units: 18 }],
      });

      await expect
        .element(dialog.getByRole("heading", { name: "Long-acting injection" }))
        .toBeVisible();
      await expect.element(dialog.getByText("18.00u basal")).toBeVisible();
      await expect.element(dialog.getByText("Related entries")).toBeVisible();
      await expect.element(dialog.getByText("4.00U", { exact: true })).toBeVisible();
      expect(dialog.getByRole("button", { name: "Edit" }).elements()).toHaveLength(0);
      expect(dialog.getByRole("textbox").elements()).toHaveLength(0);
    });

    it("returns to the details of the entry from the glucose details", async () => {
      const dialog = await clickMarker("18.0U", {
        basalInjectionMarkers: [{ id: "i1", time: mills, units: 18 }],
      });
      await dialog.getByRole("button", { name: "Glucose" }).click();
      await dialog.getByRole("button", { name: "Treatments" }).click();

      await expect
        .element(dialog.getByRole("heading", { name: "Long-acting injection" }))
        .toBeVisible();
    });
  });

  it("lists the entries near a marker that the store does not hold, by the kind of each", async () => {
    mayWrite();
    const mills = Date.now() - 60 * 60 * 1000;
    const injection = { kind: "basalInjection", data: { id: "i1", units: 18, mills } };
    const bolus = { kind: "bolus", data: { id: "b1", insulin: 4, mills } };
    lookup.mockReturnValue(remoteQuery(() => ({ entry: injection, correlated: [] })));
    readEntries.mockReturnValue(remoteQuery(() => [bolus]));
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        basalInjectionMarkers: [{ id: "i1", time: mills, units: 18 }],
        bolusMarkers: [{ time: mills, insulin: 4, treatmentId: "legacy", recordId: "b1" }],
        carbMarkers: [{ time: mills - 10 * 60 * 1000, carbs: 40 }],
        onready: () => {},
        // One store serves every test of this file.
        onstore: (store) => {
          store.boluses = [];
          store.basalInjections = [];
        },
      },
    });

    await page.getByText("18.0U", { exact: true }).click();

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByRole("button", { name: /18\.00U Long-acting/ })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: /4\.00U Insulin/ })).toBeVisible();
    expect(readEntries).toHaveBeenCalledWith({ refs: [{ kind: "bolus", id: "b1" }] });
  });

  it("lists the bolus near the marker of a food eaten an hour after its meal", async () => {
    mayWrite();
    const start = Date.now() - 2 * 60 * 60 * 1000;
    const eaten = start + 60 * 60 * 1000;
    const carb = { treatmentId: "meal", recordId: "c1" };
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        carbMarkers: [
          { time: start, carbs: 40, ...carb },
          { time: eaten, carbs: 15, ...carb, isOffset: true },
        ],
        bolusMarkers: [
          { time: start, insulin: 4, treatmentId: "early", recordId: "b1" },
          { time: eaten + 60 * 1000, insulin: 2, treatmentId: "late", recordId: "b2" },
        ],
        onready: () => {},
        onstore: (store) => {
          store.carbIntakes = [{ id: "c1", carbs: 55, mills: start }];
          store.boluses = [
            { id: "b1", insulin: 4, mills: start },
            { id: "b2", insulin: 2, mills: eaten + 60 * 1000 },
          ];
        },
      },
    });

    const glyphs = await vi.waitFor(() => {
      const found = page
        .getByTestId("glucose-plot")
        .element()
        .querySelectorAll("polygon.opacity-90[fill='var(--carbs)']");
      expect(found).toHaveLength(2);
      return found;
    });
    glyphs[1].parentElement!.dispatchEvent(new MouseEvent("click", { bubbles: true }));

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByRole("button", { name: /2\.00U/ })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: /55g/ })).toBeVisible();
    expect(dialog.getByRole("button", { name: /4\.00U/ }).elements()).toHaveLength(0);
  });

  it("drops its chrome below @2xl without redrawing the plot", async () => {
    const { rerender } = await render(Harness, {
      props: { initiallyDeferred: false, onready: () => {} },
    });

    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());
    const svg = plot.element().querySelector("svg");
    const card = plot.element().closest<HTMLElement>('[data-slot="card"]')!;
    expect(getComputedStyle(card).borderTopWidth).toBe("1px");

    await rerender({ narrow: true });

    await vi.waitFor(() => expect(getComputedStyle(card).borderTopWidth).toBe("0px"));
    expect(card.isConnected).toBe(true);
    expect(plot.element().querySelector("svg")).toBe(svg);
  });

  it("words the meal period of a carb treatment in the inspection dialog", async () => {
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        carbMarkers: [
          { time: Date.now() - 8 * 60 * 1000, carbs: 40, mealPeriod: MealPeriod.LateNight },
        ],
        onready: () => {},
      },
    });

    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());

    const box = plot.element().getBoundingClientRect();
    await userEvent.hover(plot, { position: { x: box.width - 60, y: box.height / 2 } });
    const point = await vi.waitFor(() => {
      const circle = plot.element().querySelector<SVGCircleElement>(".lc-highlight-point");
      expect(circle).not.toBeNull();
      return circle!;
    });
    await userEvent.click(point);

    await page.getByText("Treatment", { exact: true }).click();

    await expect
      .element(page.getByRole("dialog").getByText("40g Late night", { exact: true }))
      .toBeVisible();
  });

  it.each(["Glucose", "Delivery", "Treatment"])(
    "draws the limits of the person's own thresholds in the %s dialog",
    async (name) => {
      const ago = (minutes: number) => Date.now() - minutes * 60 * 1000;
      await render(Harness, {
        props: {
          initiallyDeferred: false,
          thresholds: { veryLow: 60, low: 80, high: 150, veryHigh: 210 },
          basalSeries: [{ timestamp: ago(30), rate: 0.8, scheduledRate: 0.8 }],
          carbMarkers: [{ time: ago(8), carbs: 40 }],
          onready: () => {},
        },
      });

      const plot = page.getByTestId("glucose-plot");
      await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());
      const box = plot.element().getBoundingClientRect();
      await userEvent.hover(plot, { position: { x: box.width - 60, y: box.height / 2 } });
      const point = await vi.waitFor(() => {
        const circle = plot.element().querySelector<SVGCircleElement>(".lc-highlight-point");
        expect(circle).not.toBeNull();
        return circle!;
      });
      await userEvent.click(point);
      await page.getByRole("dialog").getByText(name, { exact: true }).click();

      const limit = (kind: string) =>
        document
          .querySelector(`[role="dialog"] svg [class*="stroke-glucose-${kind}/40"]`)
          ?.getBoundingClientRect().top;
      // The response chart draws 0 to 262.5 mg/dL, the default very-high cut and its headroom, over 160 px.
      await expect
        .poll(() => (limit("low") ?? Number.NaN) - (limit("high") ?? Number.NaN), {
          timeout: 5000,
        })
        .toBeCloseTo(((150 - 80) / 262.5) * 160, 0);
    }
  );

  it("draws its axis ticks and inspection dialog in the units it is given, not the viewer's", async () => {
    glucoseUnits.current = "mg/dl";
    await render(Harness, {
      props: { initiallyDeferred: false, glucoseUnits: "mmol", onready: () => {} },
    });

    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => {
      const ticks = [...plot.element().querySelectorAll(".lc-axis-tick-label")].map(
        (tick) => tick.textContent?.trim() ?? ""
      );
      expect(ticks.some((tick) => /^\d+\.\d$/.test(tick))).toBe(true);
    });

    const box = plot.element().getBoundingClientRect();
    await userEvent.hover(plot, { position: { x: box.width - 60, y: box.height / 2 } });
    const point = await vi.waitFor(() => {
      const circle = plot.element().querySelector<SVGCircleElement>(".lc-highlight-point");
      expect(circle).not.toBeNull();
      return circle!;
    });
    await userEvent.click(point);

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByText("6.7").first()).toBeVisible();
    expect(dialog.element().textContent).not.toMatch(/(?<!\d)120(?!\d)/);
  });
});

describe("GlucoseChartCard tooltip BG check row", () => {
  // Within the proximity of either reading, so the hovered one does not matter.
  const NEAR_MINUTES_AGO = 8;

  async function renderWithCheck(units: "mg/dl" | "mmol", minutesAgo: number, glucose: number) {
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        glucoseUnits: units,
        bgCheckMarkers: [{ time: Date.now() - minutesAgo * 60 * 1000, glucose }],
        onready: () => {},
      },
    });
  }

  async function hoverLatestTooltip() {
    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());
    const box = plot.element().getBoundingClientRect();
    await userEvent.hover(plot, {
      position: { x: box.width - 60, y: box.height / 2 },
    });
    return vi.waitFor(() => {
      const tooltip = document.querySelector<HTMLElement>(".lc-tooltip-root");
      expect(tooltip).not.toBeNull();
      return tooltip!;
    });
  }

  it("shows a nearby BG check in mg/dL", async () => {
    await renderWithCheck("mg/dl", NEAR_MINUTES_AGO, 126);
    const tooltip = await hoverLatestTooltip();

    expect(tooltip.textContent).toContain("Fingerstick BG");
    expect(tooltip.textContent).toContain("126 mg/dL");
  });

  it("shows a nearby BG check in mmol/L", async () => {
    await renderWithCheck("mmol", NEAR_MINUTES_AGO, 140);
    const tooltip = await hoverLatestTooltip();

    expect(tooltip.textContent).toContain("Fingerstick BG");
    expect(tooltip.textContent).toContain("7.8 mmol/L");
  });

  it("shows no row for a BG check far from the reading", async () => {
    await renderWithCheck("mg/dl", 40, 126);
    const tooltip = await hoverLatestTooltip();

    expect(tooltip.textContent).toContain("Glucose");
    expect(tooltip.textContent).not.toContain("Fingerstick BG");
  });
});

describe("GlucoseChartCard fingerstick reading", () => {
  const MINUTE = 60 * 1000;

  async function plotReady() {
    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());
    return plot;
  }

  async function clickLatestReading(plot: ReturnType<typeof page.getByTestId>) {
    const box = plot.element().getBoundingClientRect();
    await userEvent.hover(plot, {
      position: { x: box.width - 60, y: box.height / 2 },
    });
    const point = await vi.waitFor(() => {
      const circle = plot.element().querySelector<SVGCircleElement>(".lc-highlight-point");
      expect(circle).not.toBeNull();
      return circle!;
    });
    await userEvent.click(point);
  }

  const check = (minutesAgo: number, mgdl: number) => {
    const time = Date.now() - minutesAgo * MINUTE;
    return {
      bgCheckMarkers: [{ time, glucose: mgdl, recordId: "f1" }],
      onstore: (store: RealtimeStore) => {
        store.bgChecks = [{ id: "f1", mgdl, glucose: mgdl, units: GlucoseUnit.MgDl, mills: time }];
      },
    };
  };
  const mayChange = (...permissions: string[]) => {
    pageState.data = { effectivePermissions: permissions };
  };
  const props = { initiallyDeferred: false, onready: () => {} };

  async function checkMarker() {
    const plot = await plotReady();
    return vi.waitFor(() => {
      const found = plot.element().querySelector('polygon[points="0,-7 7,0 0,7 -7,0"]');
      expect(found).not.toBeNull();
      return found!;
    });
  }

  const clickCheck = async () =>
    (await checkMarker()).dispatchEvent(new MouseEvent("click", { bubbles: true }));

  it.each([
    ["mg/dl" as const, /250 mg\/dL/],
    ["mmol" as const, /13\.9 mmol\/L/],
  ])(
    "lists the check beside a clicked reading once in %s, and opens it",
    async (units, written) => {
      glucoseUnits.current = units;
      mayChange("glucose.readwrite");
      try {
        // Far above the readings, so its marker is not over the point the click lands on.
        await render(Harness, { props: { ...props, ...check(9, 250) } });
        await clickLatestReading(await plotReady());

        const dialog = page.getByRole("dialog");
        await expect.element(dialog.getByRole("button", { name: written })).toBeVisible();
        expect(dialog.getByText(written).elements()).toHaveLength(1);
        await dialog.getByRole("button", { name: written }).click();
        await expect.element(dialog.getByLabelText(/^Glucose/)).toHaveValue(250);
      } finally {
        glucoseUnits.current = "mg/dl";
      }
    }
  );

  it.each(["nocturne", "nightscout"] as const)(
    "opens the form of a check whose marker is clicked in the %s theme, for a person who may change it",
    async (theme) => {
      colorTheme.current = theme;
      mayChange("glucose.readwrite");
      try {
        await render(Harness, { props: { ...props, ...check(20, 126) } });
        await clickCheck();

        await expect.element(page.getByRole("dialog").getByLabelText(/^Glucose/)).toHaveValue(126);
      } finally {
        colorTheme.current = "nocturne";
      }
    }
  );

  it("takes no click beside the plot for a check older than the window", async () => {
    const windowMinutes = glucoseChartLookback.current * 60;
    const at = (minutesAgo: number) => ({
      time: Date.now() - minutesAgo * MINUTE,
      glucose: 126,
      recordId: `f${minutesAgo}`,
    });
    await render(Harness, {
      props: {
        ...props,
        bgCheckMarkers: [at(windowMinutes + 5), at(windowMinutes - 15)],
      },
    });
    const plot = await plotReady();
    const [older, shown] = await vi.waitFor(() => {
      const found = plot.element().querySelectorAll('polygon[points="0,-7 7,0 0,7 -7,0"]');
      expect(found).toHaveLength(2);
      return found;
    });
    const under = (marker: Element) => {
      const { left, top, width, height } = marker.getBoundingClientRect();
      return document.elementFromPoint(left + width / 2, top + height / 2);
    };

    // The page takes no pointer until the dialog of an earlier test has gone.
    await vi.waitFor(() => expect(under(shown)).toBe(shown));
    expect(older.getBoundingClientRect().left).toBeGreaterThan(0);
    expect(under(older)).not.toBe(older);
  });

  it.each([
    ["may only read", "glucose.read"],
    ["may change only treatments", "treatments.readwrite"],
  ])("opens the details of a check whose marker is clicked by a person who %s", async (_, may) => {
    mayChange(may);
    await render(Harness, { props: { ...props, ...check(20, 126) } });
    await clickCheck();

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByRole("heading")).toMatchTextContent(/BG check/);
    await expect.element(dialog.getByText("126 mg/dL")).toBeVisible();
    expect(dialog.getByRole("button", { name: "Edit" }).elements()).toHaveLength(0);
  });

  it("lists the bolus and the check near a clicked check", async () => {
    mayChange("glucose.readwrite", "treatments.readwrite");
    const { onstore, ...drawn } = check(20, 126);
    const time = Date.now() - 18 * MINUTE;
    await render(Harness, {
      props: {
        ...props,
        ...drawn,
        bolusMarkers: [{ time, insulin: 3.5, recordId: "b1" }],
        onstore: (store) => {
          onstore(store);
          store.boluses = [{ id: "b1", insulin: 3.5, mills: time }];
        },
      },
    });
    await clickCheck();

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByRole("button", { name: /126 mg\/dL/ })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: /3\.50U/ })).toBeVisible();
    expect(dialog.getByRole("listitem").elements()).toHaveLength(2);
  });

  it.each([
    ["a HIGH", [{ sgv: 390 }, { sgv: 401, outsideSensorRange: "Above" }], /^\s*HIGH/, null],
    [
      "a reading after a LOW",
      [{ sgv: 60 }, { sgv: 39, outsideSensorRange: "Below" }, { sgv: 50 }],
      /^\s*50\s+mg/,
      null,
    ],
    [
      "a reading after a measured one",
      [{ sgv: 60 }, { sgv: 55 }, { sgv: 50 }],
      /^\s*50\s+mg/,
      /Delta\s*[-\u2212]5\s+mg\/dL/,
    ],
  ])(
    "opens %s with its value, and a change only from the reading before it",
    async (_name, readings, value, delta) => {
      await render(Harness, {
        props: {
          initiallyDeferred: false,
          glucoseUnits: "mg/dl",
          glucoseData: readings.map((r, i) => ({
            ...r,
            // The click lands 15 minutes back, on the last of them.
            time: Date.now() - (readings.length + 2 - i) * 5 * MINUTE,
          })),
          onready: () => {},
        },
      });
      await clickLatestReading(await plotReady());

      const dialog = page.getByRole("dialog");
      await expect.element(dialog.getByRole("heading")).toMatchTextContent(value);
      if (delta) await expect.element(dialog).toMatchTextContent(delta);
      else expect(dialog.getByText("Delta", { exact: true }).elements()).toHaveLength(0);
    }
  );

  it("opens the glucose view directly where no check is near the clicked reading", async () => {
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        bgCheckMarkers: [{ time: Date.now() - 40 * MINUTE, glucose: 126, recordId: "f1" }],
        onready: () => {},
      },
    });
    await clickLatestReading(await plotReady());

    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByRole("heading")).toMatchTextContent(/^\s*110\s+mg/);
  });

  describe("hovered where a reading is near", () => {
    it("keeps the reading's row and crosshair point on a BG check over it", async () => {
      await render(Harness, {
        props: {
          initiallyDeferred: false,
          bgCheckMarkers: [{ time: Date.now() - 10 * MINUTE, glucose: 110 }],
          onready: () => {},
        },
      });
      const plot = await plotReady();
      const diamond = await vi.waitFor(() => {
        const found = plot
          .element()
          .querySelector<SVGElement>('polygon[points="0,-7 7,0 0,7 -7,0"]');
        expect(found).not.toBeNull();
        return found!;
      });
      // The reading's crosshair point sits over the diamond once it shows, so the pointer goes to the plot.
      const at = diamond.getBoundingClientRect();
      const box = plot.element().getBoundingClientRect();
      await userEvent.hover(plot, {
        position: {
          x: at.left + at.width / 2 - box.left,
          y: at.top + at.height / 2 - box.top,
        },
      });

      await vi.waitFor(() => {
        const tooltip = document.querySelector(".lc-tooltip-root");
        expect(tooltip?.textContent).toContain("Glucose");
        expect(tooltip?.textContent).toContain("Fingerstick BG");
      });
      await vi.waitFor(() => expect(document.querySelector(".lc-highlight-point")).not.toBeNull());
    });
  });

  describe("hovered where no reading is near", () => {
    const NO_READINGS = { glucoseData: [] };

    async function hoverMarker(selector: string) {
      const plot = await plotReady();
      const marker = await vi.waitFor(() => {
        const found = plot.element().querySelector<SVGElement>(selector);
        expect(found).not.toBeNull();
        return found!;
      });
      await userEvent.hover(marker);
      await vi.waitFor(() => expect(document.querySelector(".lc-tooltip-root")).not.toBeNull());
      // The plot's own pointer handling hides the tooltip a tick after a move it does not own.
      await new Promise((resolve) => setTimeout(resolve, 100));
      const tooltip = document.querySelector<HTMLElement>(".lc-tooltip-root");
      expect(tooltip).not.toBeNull();
      return tooltip!;
    }

    it("shows a BG check's value, with no glucose row", async () => {
      await render(Harness, {
        props: {
          initiallyDeferred: false,
          ...NO_READINGS,
          bgCheckMarkers: [{ time: Date.now() - 20 * MINUTE, glucose: 126 }],
          onready: () => {},
        },
      });
      const tooltip = await hoverMarker('polygon[points="0,-7 7,0 0,7 -7,0"]');

      expect(tooltip.textContent).toContain("Fingerstick BG");
      expect(tooltip.textContent).toContain("126 mg/dL");
      expect(tooltip.textContent).not.toContain("Glucose");
      expect(document.querySelector(".lc-highlight-point")).toBeNull();
    });

    it("shows a bolus's dose", async () => {
      await render(Harness, {
        props: {
          initiallyDeferred: false,
          ...NO_READINGS,
          bolusMarkers: [{ time: Date.now() - 20 * MINUTE, insulin: 3.5 }],
          onready: () => {},
        },
      });
      const tooltip = await hoverMarker("polygon.fill-insulin-bolus");

      expect(tooltip.textContent).toContain("Bolus");
      expect(tooltip.textContent).toContain("3.5");
      expect(tooltip.textContent).not.toContain("Glucose");
    });

    it("shows a carb entry's grams", async () => {
      await render(Harness, {
        props: {
          initiallyDeferred: false,
          ...NO_READINGS,
          carbMarkers: [{ time: Date.now() - 20 * MINUTE, carbs: 45 }],
          onready: () => {},
        },
      });
      const tooltip = await hoverMarker('polygon[fill="var(--carbs)"]');

      expect(tooltip.textContent).toContain("Carbs");
      expect(tooltip.textContent).toContain("45");
      expect(tooltip.textContent).not.toContain("Glucose");
    });
  });
});

describe("GlucoseChartCard details of the clicked point", () => {
  const ago = (minutes: number) => Date.now() - minutes * 60 * 1000;

  /** Clicks the point nearest the right edge. */
  async function clickPoint(props: object) {
    await render(Harness, {
      props: { initiallyDeferred: false, glucoseUnits: "mg/dl", onready: () => {}, ...props },
    });
    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());
    const box = plot.element().getBoundingClientRect();
    await userEvent.hover(plot, { position: { x: box.width - 60, y: box.height / 2 } });
    const point = await vi.waitFor(() => {
      const circle = plot.element().querySelector<SVGCircleElement>(".lc-highlight-point");
      expect(circle).not.toBeNull();
      return circle!;
    });
    await userEvent.click(point);
    return page.getByRole("dialog");
  }

  /** Opens one of the views that the picker offers at that point. */
  async function openView(name: "Glucose" | "Delivery" | "Treatment", props: object) {
    const dialog = await clickPoint(props);
    await dialog.getByText(name, { exact: true }).click();
    return dialog;
  }

  /** One amount at each reading's time, so the pointer is on a current one. */
  const everyFiveMinutes = (value: number) =>
    Array.from({ length: 12 }, (_, i) => ({ timestamp: ago(60 - i * 5), value }));
  const looping = {
    basalSeries: [
      {
        timestamp: ago(60),
        rate: 2,
        scheduledRate: 0.8,
        origin: BasalDeliveryOrigin.Algorithm,
      },
    ],
    iobSeries: everyFiveMinutes(2),
    cobSeries: everyFiveMinutes(30),
  };

  it.each([
    ["with a notice after the last pump sync", 60, 1],
    ["with no notice while the pump syncs", 1, 0],
  ])(
    "gives the delivered and the scheduled rate in the delivery details, %s",
    async (_, synced, notices) => {
      const dialog = await openView("Delivery", { ...looping, lastPumpSyncMills: ago(synced) });

      await expect.element(dialog.getByRole("heading")).toMatchTextContent(/2\.00 U\/hr/);
      await expect.element(dialog.getByText("Scheduled: 0.80 U/hr")).toBeVisible();
      expect(dialog.getByText(/possibly out of date/).elements()).toHaveLength(notices);
    }
  );

  it.each([
    [
      "Delivery",
      /2\.50 U\/hr\s*Extended bolus/,
      /The bolus of 5\.00U at .+ includes the insulin above the scheduled basal/,
    ],
    ["Treatment", /5\.00U/, /It is the same insulin/],
    [
      "Glucose",
      /mg\/dL/,
      /The bolus of 5\.00U at .+ includes the insulin above the scheduled basal/,
    ],
  ] as const)(
    "says in the %s details that a bolus and the basal are one delivery",
    async (name, heading, said) => {
      const dialog = await openView(name, {
        bolusMarkers: [{ time: ago(8), insulin: 5, extendedPartInBasal: true }],
        basalSeries: [
          {
            timestamp: ago(60),
            rate: 1,
            scheduledRate: 1,
            origin: BasalDeliveryOrigin.Scheduled,
            drawn: {
              rate: 2.5,
              origin: BasalDeliveryOrigin.ExtendedBolus,
              countedByBolus: { treatmentId: "b", time: ago(8), insulin: 5 },
            },
          },
        ],
      });

      await expect.element(dialog.getByRole("heading")).toMatchTextContent(heading);
      await expect.element(dialog.getByText(said)).toBeVisible();
    }
  );

  it("opens the record behind a treatment from its details", async () => {
    mayWrite();
    const dialog = await openView("Treatment", {
      bolusMarkers: [{ time: ago(8), insulin: 5, treatmentId: "upload1", recordId: "b1" }],
      onstore: (store: RealtimeStore) => {
        store.boluses = [{ id: "b1", insulin: 5, mills: ago(8) }];
      },
    });

    await dialog.getByRole("button", { name: /Edit/ }).click();

    await expect.element(page.getByRole("dialog").getByLabelText("Insulin (U)")).toHaveValue(5);
  });

  it("lists what is near the marker, not near the point or the meal, when a food eaten later is edited from its details", async () => {
    mayWrite();
    const carb = { treatmentId: "meal", recordId: "c1" };
    const dialog = await openView("Treatment", {
      carbMarkers: [
        { time: ago(50), carbs: 40, ...carb },
        { time: ago(14), carbs: 15, ...carb, isOffset: true },
      ],
      bolusMarkers: [{ time: ago(50), insulin: 4, treatmentId: "early", recordId: "b1" }],
      deviceEventMarkers: [
        {
          time: ago(18),
          eventType: DeviceEventType.SiteChange,
          treatmentId: "site",
          recordId: "d1",
        },
      ],
      onstore: (store: RealtimeStore) => {
        store.carbIntakes = [{ id: "c1", carbs: 55, mills: ago(50) }];
        store.boluses = [{ id: "b1", insulin: 4, mills: ago(50) }];
        store.deviceEvents = [{ id: "d1", eventType: DeviceEventType.SiteChange, mills: ago(18) }];
      },
    });

    await dialog.getByRole("button", { name: /Edit/ }).click();

    await expect.element(dialog.getByRole("button", { name: /55g/ })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: /Device event/ })).toBeVisible();
    expect(dialog.getByRole("button", { name: /4\.00U/ }).elements()).toHaveLength(0);
  });

  it("offers no edit in the treatment details to a person who may only read", async () => {
    pageState.data = { effectivePermissions: ["treatments.read"] };
    const dialog = await openView("Treatment", {
      bolusMarkers: [{ time: ago(8), insulin: 5, treatmentId: "upload1", recordId: "b1" }],
      carbMarkers: [{ time: ago(8), carbs: 40, recordId: "c1" }],
    });

    await expect.element(dialog.getByRole("heading")).toMatchTextContent(/5\.00U/);
    expect(dialog.getByRole("button", { name: "Edit" }).elements()).toHaveLength(0);
  });

  it.each([
    [
      "a person who may change only devices",
      "devices.readwrite",
      "Select data to inspect or an entry to edit.",
    ],
    ["a person who may only read", "devices.read", "Select data to inspect or an entry."],
  ])("lists the site change near a point to %s", async (_, permission, said) => {
    pageState.data = { effectivePermissions: [permission] };
    const site = { id: "d1", eventType: DeviceEventType.SiteChange, mills: ago(8) };
    const { eventType } = site;
    const dialog = await clickPoint({
      deviceEventMarkers: [{ time: ago(8), eventType, treatmentId: "upload1", recordId: "d1" }],
      onstore: (store: RealtimeStore) => {
        store.deviceEvents = [site];
      },
    });

    await expect.element(dialog.getByText(said, { exact: true })).toBeVisible();
    await expect.element(dialog.getByRole("button", { name: /Device event/ })).toBeVisible();
  });

  it("does not name a basal area that the legend hides", async () => {
    const dialog = await openView("Treatment", {
      basalShown: false,
      bolusMarkers: [{ time: ago(8), insulin: 5, extendedPartInBasal: true }],
    });

    await expect.element(dialog.getByRole("heading")).toMatchTextContent(/5\.00U/);
    expect(dialog.getByText(/It is the same insulin/).elements()).toHaveLength(0);
  });

  it("gives the insulin and the carbs on board each its own amount in the glucose details", async () => {
    const dialog = await openView("Glucose", looping);

    await expect.element(dialog).toMatchTextContent(/IOB\s*2\.0 U/);
    await expect.element(dialog).toMatchTextContent(/COB\s*30 g/);
  });

  const sensorError = {
    glucoseData: [{ time: ago(90), sgv: 110 }],
    invalidGlucoseData: [{ time: ago(10), sgv: 41 }],
    carbMarkers: [{ time: ago(8), carbs: 40 }],
  };

  it("opens a reading the sensor marked invalid as a sensor error, in no range", async () => {
    const dialog = await openView("Glucose", sensorError);

    await expect
      .element(dialog.getByRole("heading"))
      .toMatchTextContent(/^\s*41\s*mg\/dL\s*Sensor error\s*$/);
  });

  it("gives no glucose beside a treatment at a reading the sensor marked invalid", async () => {
    const dialog = await openView("Treatment", sensorError);

    await expect.element(dialog.getByRole("heading")).toMatchTextContent(/40g/);
    expect(dialog.getByText("BG at time").elements()).toHaveLength(0);
  });
});

describe("GlucoseChartCard glucose axis", () => {
  const MINUTE = 60 * 1000;
  const CHECK = 'polygon[points="0,-7 7,0 0,7 -7,0"]';

  const glucoseTicks = (plot: Element) =>
    [...plot.querySelectorAll(".lc-axis-tick-label")]
      .map((tick) => tick.textContent?.trim() ?? "")
      .filter((tick) => /^\d+$/.test(tick))
      .map(Number);

  it("draws a person's finger sticks when there are no sensor readings", async () => {
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        glucoseUnits: "mg/dl",
        glucoseData: [],
        bgCheckMarkers: [
          { time: Date.now() - 90 * MINUTE, glucose: 126 },
          { time: Date.now() - 20 * MINUTE, glucose: 410 },
        ],
        onready: () => {},
      },
    });

    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => expect(plot.element().querySelectorAll(CHECK)).toHaveLength(2));
    const box = plot.element().getBoundingClientRect();
    for (const check of plot.element().querySelectorAll(CHECK)) {
      const { top, bottom } = check.getBoundingClientRect();
      expect(top).toBeGreaterThanOrEqual(box.top);
      expect(bottom).toBeLessThanOrEqual(box.bottom);
    }
    expect(Math.max(...glucoseTicks(plot.element()))).toBe(400);
  });

  // PlotSnapshot.render.test.ts holds the server's first paint to the same labels for the same data.
  it("sizes the axis to a finger stick above the readings, as the first paint does", async () => {
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        glucoseUnits: "mg/dl",
        glucoseData: [{ time: Date.now() - 5 * MINUTE, sgv: 120 }],
        bgCheckMarkers: [{ time: Date.now() - 20 * MINUTE, glucose: 410 }],
        onready: () => {},
      },
    });

    await vi.waitFor(() =>
      expect(glucoseTicks(page.getByTestId("glucose-plot").element())).toEqual([
        0, 100, 200, 300, 400,
      ])
    );
  });

  const callersForecast = (now: number) => ({
    timestamp: new Date(now),
    currentBg: null,
    delta: null,
    eventualBg: null,
    iob: null,
    cob: null,
    sensitivityRatio: null,
    intervalMinutes: 5,
    curves: {
      main: [120, 260, 400].map((value, i) => ({ timestamp: now + i * 5 * MINUTE, value })),
      iobOnly: [],
      uam: [],
      cob: [],
      zeroTemp: [],
    },
  });

  it("draws a caller's forecast in the plot and the strip, and holds the axis above it, with no prediction service", async () => {
    const now = Date.now();
    const { container } = await render(Harness, {
      props: {
        initiallyDeferred: false,
        glucoseUnits: "mg/dl",
        glucoseData: [{ time: now - 5 * MINUTE, sgv: 120 }],
        showPredictions: true,
        externalPredictionData: callersForecast(now),
        onready: () => {},
      },
    });

    const forecastLine = await vi.waitFor(() => {
      const line = container.querySelector<SVGPathElement>("path.stroke-primary\\/60");
      expect(line).not.toBeNull();
      return line!;
    });
    // The strip clips its line, so the box of the line is compared with the plot's own top.
    await vi.waitFor(() => expect(forecastLine.getBBox().y).toBeGreaterThan(0));
    const plot = page.getByTestId("glucose-plot").element();
    await vi.waitFor(() => expect(plot.querySelector("path.stroke-pred-main")).not.toBeNull());
    expect(Math.max(...glucoseTicks(plot))).toBe(400);
  });

  it.each([true, false])("says when the forecast is an estimate: %s", async (isEstimate) => {
    const now = Date.now();
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        glucoseUnits: "mg/dl",
        glucoseData: [{ time: now - 5 * MINUTE, sgv: 401 }],
        showPredictions: true,
        externalPredictionData: { ...callersForecast(now), isEstimate },
        onready: () => {},
      },
    });

    const plot = page.getByTestId("glucose-plot").element();
    await vi.waitFor(() => expect(plot.querySelector("path.stroke-pred-main")).not.toBeNull());
    expect(page.getByTestId("forecast-estimate").elements()).toHaveLength(isEstimate ? 1 : 0);
  });

  it("draws no forecast and holds no axis for one when the chart's options show none", async () => {
    const now = Date.now();
    const { container } = await render(Harness, {
      props: {
        initiallyDeferred: false,
        glucoseUnits: "mg/dl",
        glucoseData: [{ time: now - 5 * MINUTE, sgv: 120 }],
        showPredictions: false,
        externalPredictionData: callersForecast(now),
        onready: () => {},
      },
    });

    const plot = page.getByTestId("glucose-plot").element();
    await vi.waitFor(() => expect(glucoseTicks(plot).length).toBeGreaterThan(0));
    expect(plot.querySelector("path.stroke-pred-main")).toBeNull();
    expect(container.querySelector("path.stroke-primary\\/60")).toBeNull();
    expect(Math.max(...glucoseTicks(plot))).toBeLessThan(400);
  });
});

describe("GlucoseChartCard in the Nightscout theme", () => {
  afterEach(() => {
    colorTheme.current = "nocturne";
  });

  function chartHeights(frame: HTMLElement) {
    return [
      frame.style.getPropertyValue("--ns-focus-height"),
      frame.style.getPropertyValue("--ns-context-height"),
    ];
  }

  /** index.js: the window below the chart's top, less a 10px margin. */
  function expectedHeights(frame: HTMLElement) {
    const available = Math.max(
      360,
      window.innerHeight - (frame.getBoundingClientRect().top + window.scrollY) - 10
    );
    return [`${Math.round(available * 0.7)}px`, `${Math.round(available * 0.3)}px`];
  }

  async function renderNightscoutChart() {
    colorTheme.current = "nightscout";
    await render(Harness, { props: { initiallyDeferred: false, onready: () => {} } });
    return vi.waitFor(() => {
      const el = page.getByTestId("nightscout-chart").element() as HTMLElement;
      expect(el).not.toBeNull();
      return el;
    });
  }

  it("gives the window below the chart's top 70% to the focus chart and 30% to the context chart", async () => {
    const frame = await renderNightscoutChart();

    await vi.waitFor(() => expect(chartHeights(frame)).toEqual(expectedHeights(frame)));
    const plot = page.getByTestId("glucose-plot").element();
    expect(plot.closest('[data-slot="card"]')).toBeNull();
  });

  it("measures again when the content above the chart changes height", async () => {
    const spacer = document.createElement("div");
    document.body.prepend(spacer);
    try {
      const frame = await renderNightscoutChart();
      await vi.waitFor(() => expect(chartHeights(frame)).toEqual(expectedHeights(frame)));
      const before = chartHeights(frame);

      spacer.style.height = "100px";

      await vi.waitFor(() => {
        expect(chartHeights(frame)).toEqual(expectedHeights(frame));
        expect(chartHeights(frame)).not.toEqual(before);
      });
    } finally {
      spacer.remove();
    }
  });
});
