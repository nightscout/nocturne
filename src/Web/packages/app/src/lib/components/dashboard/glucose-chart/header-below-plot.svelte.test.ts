import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";

vi.mock("#lib/api/chart-data.remote.js", async () => {
  const { emptyChartDataQuery } = await import("#lib/test-stubs/empty-chart-data.js");
  return { getChartData: vi.fn(() => emptyChartDataQuery()) };
});
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() =>
    remoteQuery(() => ({ available: true, source: "OrefWasm", missingSetting: null }))
  ),
}));
vi.mock("#lib/api/generated/metadatas.generated.remote.js", async () => {
  const { servedChartOptions } = await import("#lib/test-fixtures/served-chart-options.js");
  return { getChartOptions: () => remoteQuery(() => servedChartOptions) };
});

import {
  colorTheme,
  glucoseChartLookback,
  predictionMinutes,
} from "#lib/stores/appearance-store.svelte.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import type { NewestReadingPosition } from "./engine/newest-reading-position.svelte";
import Harness from "./NewestReadingHarness.test.svelte";

const readings = () =>
  Array.from({ length: 60 }, (_, i) => ({
    time: Date.now() - (60 - i) * 5 * 60_000,
    sgv: 100 + i,
  }));

const plot = () => page.getByTestId("glucose-plot").element();
const card = () => page.getByTestId("card-box").element().firstElementChild!;
const top = (element: Element) => element.getBoundingClientRect().top;

/** Drags the left end of the overview's window to the middle of it. */
async function zoom() {
  const handle = await vi.waitFor(() => {
    const found = document.querySelector(".mini-overview-chart [data-position=left]");
    expect(found).not.toBeNull();
    return found!;
  });
  const right = document.querySelector(".mini-overview-chart [data-position=right]")!;
  const from = handle.getBoundingClientRect();
  const to = (from.left + right.getBoundingClientRect().left) / 2;
  const event = (type: string, clientX: number) =>
    new PointerEvent(type, {
      bubbles: true,
      button: 0,
      pointerId: 1,
      clientX,
      clientY: from.top + 5,
    });
  handle.dispatchEvent(event("pointerdown", from.left + 2));
  window.dispatchEvent(event("pointermove", to));
  window.dispatchEvent(event("pointerup", to));
  await expect.element(page.getByText("Zoomed view")).toBeVisible();
}

describe.each([390, 1280])("the header below the plot, %ipx wide", (width) => {
  beforeEach(async () => {
    glucoseChartLookback.current = 6;
    await page.viewport(width, 1100);
  });
  afterEach(() => (colorTheme.current = "nocturne"));

  async function mount(headerBelowPlot?: boolean) {
    const reports: (NewestReadingPosition | null)[] = [];
    const { rerender } = await render(Harness, {
      readings: readings(),
      onreport: (position: NewestReadingPosition | null) => reports.push(position),
      onstore: (store: RealtimeStore) => {
        store.entries = [];
        store.now = Date.now();
      },
      card: { showPredictions: true, headerBelowPlot },
    });
    await expect.element(page.getByRole("radio", { name: "Cone" })).toBeVisible();
    await vi.waitFor(() => expect(plot().querySelector("svg circle")).not.toBeNull());
    return { rerender, reports };
  }

  /** What a person meets on the way down the card, by where it is on the screen. */
  const seen = () =>
    [
      { name: "title", element: page.getByText("Blood glucose", { exact: true }).element() },
      { name: "forecast", element: page.getByRole("radio", { name: "Cone" }).element() },
      { name: "plot", element: plot() },
      { name: "zoom", element: page.getByText("Zoomed view").element() },
      { name: "overview", element: document.querySelector(".mini-overview-chart")! },
    ].sort((a, b) => {
      const [first, second] = [
        a.element.getBoundingClientRect(),
        b.element.getBoundingClientRect(),
      ];
      const oneRow = first.top < second.bottom && second.top < first.bottom;
      return oneRow ? first.left - second.left : first.top - second.top;
    });
  const inDocumentOrder = (elements: Element[]) =>
    elements.every(
      (element, i) =>
        i === 0 ||
        elements[i - 1].compareDocumentPosition(element) & Node.DOCUMENT_POSITION_FOLLOWING
    );

  it("is above it unless asked for", async () => {
    await mount();
    await zoom();
    const names = seen().map(({ name }) => name);
    expect(names.slice(-2)).toEqual(["plot", "overview"]);
    expect(names.slice(0, 3).sort()).toEqual(["forecast", "title", "zoom"]);
  });

  it("puts the title, the forecast controls and Reset zoom between the plot and the overview, in the order they are read", async () => {
    await mount(true);
    await zoom();
    const met = seen();
    expect(met[0].name).toBe("plot");
    expect(
      met
        .slice(1, 4)
        .map(({ name }) => name)
        .sort()
    ).toEqual(["forecast", "title", "zoom"]);
    expect(met[3].name).toBe("zoom");
    expect(met[4].name).toBe("overview");
    expect(inDocumentOrder(met.map(({ element }) => element))).toBe(true);
    expect(page.getByText("Blood glucose", { exact: true }).elements()).toHaveLength(1);
    for (const { element } of met.slice(1, 4)) {
      const { left, right } = element.getBoundingClientRect();
      expect(left).toBeGreaterThanOrEqual(0);
      expect(right).toBeLessThanOrEqual(width);
    }
  });

  it("takes the keyboard from the forecast controls to Reset zoom", async () => {
    await mount(true);
    await zoom();
    (page.getByRole("radio", { name: "Cone" }).element() as HTMLElement).focus();
    const focused: string[] = [];
    for (let i = 0; i < 2; i++) {
      await userEvent.keyboard("{Tab}");
      focused.push(document.activeElement?.textContent?.trim() ?? "");
    }
    expect(focused[1]).toBe("Reset zoom");
  });

  const resets = () => page.getByRole("button", { name: "Reset zoom" });
  const inOverview = () =>
    resets()
      .elements()
      .filter((button) => button.closest(".mini-overview-chart"));
  const viewing = () => page.getByText("Viewing:").element().parentElement!.textContent;
  /** The hours that the chart shows when it is not zoomed, and its forecast. */
  const wholeView = () => `(${glucoseChartLookback.current * 60 + predictionMinutes.current}`;

  it("leaves one Reset zoom, beside the times, that brings back the whole view", async () => {
    await mount(true);
    await zoom();
    expect(viewing()).not.toContain(wholeView());
    expect(resets().elements()).toHaveLength(1);
    expect(inOverview()).toHaveLength(0);

    (resets().element() as HTMLElement).focus();
    await userEvent.keyboard("{Enter}");
    await expect.element(page.getByText("Zoomed view")).not.toBeInTheDocument();
    expect(viewing()).toContain(wholeView());
    expect(document.activeElement!.textContent!.trim()).toBe("Blood glucose");
    await userEvent.keyboard("{Tab}");
    expect(document.activeElement!.closest("[data-testid=prediction-controls]")).not.toBeNull();
  });

  it("keeps both Reset zoom buttons above the plot, and each brings back the whole view", async () => {
    await mount();
    for (const which of [0, 1, 0]) {
      await zoom();
      expect(resets().elements()).toHaveLength(2);
      expect(inOverview()).toHaveLength(1);
      expect(document.activeElement, "a new zoom takes no focus").toBe(document.body);
      const button = resets().nth(which).element() as HTMLElement;
      button.focus();
      button.click();
      await expect.element(page.getByText("Zoomed view")).not.toBeInTheDocument();
      expect(document.activeElement).toBe(document.body);
      expect(viewing()).toContain(wholeView());
    }
  });

  it("keeps the focus on Reset zoom when the page changes in a window that was left", async () => {
    const { rerender } = await mount();
    await zoom();
    const held = resets().nth(1).element() as HTMLElement;
    held.focus();
    held.dispatchEvent(new FocusEvent("focusout", { bubbles: true }));
    await new Promise((resolve) => setTimeout(resolve));
    await rerender({ card: { showPredictions: true, headerBelowPlot: true } });
    await vi.waitFor(() => expect(document.activeElement).toBe(resets().element()));
  });

  it("takes the focus from no other control", async () => {
    const { rerender } = await mount();
    await zoom();
    (resets().nth(1).element() as HTMLElement).focus();
    const other = document.createElement("button");
    document.body.append(other);
    onTestFinished(() => other.remove());
    other.focus();
    await rerender({ card: { showPredictions: true, headerBelowPlot: true } });
    await vi.waitFor(() => expect(resets().elements()).toHaveLength(1));
    expect(document.activeElement).toBe(other);
  });

  it.each([
    ["the overview's button, that goes", 1, false],
    ["the button beside the times, that moves", 0, false],
    ["the button beside the times, back above the plot", 0, true],
  ])("keeps the focus on Reset zoom from %s", async (_, which, below) => {
    const { rerender } = await mount(below);
    await zoom();
    const held = resets().nth(which).element() as HTMLElement;
    held.focus();
    await rerender({ card: { showPredictions: true, headerBelowPlot: !below } });
    await vi.waitFor(() => expect(held.isConnected).toBe(false));
    await vi.waitFor(() => expect(document.activeElement).toBe(resets().first().element()));
  });

  it("leaves 36px free above the plot, also when zoomed", async () => {
    await mount(true);
    const free = () => top(plot()) - top(card());
    // A border of 1px is part of the card on a wide page.
    expect(free()).toBeGreaterThanOrEqual(36);
    expect(free()).toBeLessThanOrEqual(37);
    await zoom();
    expect(free()).toBeLessThanOrEqual(37);
  });

  it("moves the reported position with the plot", async () => {
    const { rerender, reports } = await mount();
    await vi.waitFor(() => expect(reports.at(-1)).toBeTruthy());
    const offset = () => reports.at(-1)!.y - (top(plot()) - top(card()));
    const before = offset();
    const { y } = reports.at(-1)!;
    await rerender({ card: { showPredictions: true, headerBelowPlot: true } });
    await vi.waitFor(() => expect(reports.at(-1)!.y).toBeLessThan(y));
    await vi.waitFor(() => expect(offset()).toBeCloseTo(before, 0));
  });

  it("changes nothing in the Nightscout theme, which has no header", async () => {
    colorTheme.current = "nightscout";
    await render(Harness, { readings: readings(), card: { headerBelowPlot: true } });
    await vi.waitFor(() => expect(plot().querySelector("svg circle")).not.toBeNull());
    expect(top(plot())).toBe(top(card()));
    expect(page.getByText("Blood glucose", { exact: true }).elements()).toHaveLength(0);
  });
});
