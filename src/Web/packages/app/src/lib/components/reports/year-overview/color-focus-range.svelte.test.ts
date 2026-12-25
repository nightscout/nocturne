import { describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import Harness from "./ColorFocusRange.test-harness.svelte";

function elementOf<T extends Element>(locator: { element(): Element }, type: new () => T): T {
  const element = locator.element();
  if (!(element instanceof type)) throw new TypeError(`Expected a ${type.name}`);
  return element;
}

const minimumInput = (metric = "TDD") =>
  page.getByRole("spinbutton", { name: `${metric} focus minimum` });
const maximumInput = (metric = "TDD") =>
  page.getByRole("spinbutton", { name: `${metric} focus maximum` });
const minimumSlider = (metric = "TDD") =>
  page.getByRole("slider", { name: `${metric} focus minimum` });
const maximumSlider = (metric = "TDD") =>
  page.getByRole("slider", { name: `${metric} focus maximum` });
const rangeInput = (end: "low" | "high", metric = "TDD") =>
  page.getByRole("spinbutton", { name: `${metric} ${end} color position` });
const rangeSlider = (end: "low" | "high", metric = "TDD") =>
  page.getByRole("slider", { name: `${metric} ${end} color position` });
const boundaryInput = (n: number, metric = "TDD") =>
  page.getByRole("spinbutton", { name: `${metric} color boundary ${n}`, exact: true });
const boundarySlider = (n: number, metric = "TDD") =>
  page.getByRole("slider", { name: `${metric} color boundary ${n}`, exact: true });
const addBoundary = () => page.getByRole("button", { name: "Color boundary", exact: true });
const swap = () => page.getByRole("button", { name: "Swap TDD end colors" });
const selected = (what: "window" | "range" | "boundaries" | "ends") =>
  page.getByTestId(`selected-${what}`);
function pick(label: string, hex: string) {
  const input = elementOf(page.getByLabelText(label, { exact: true }), HTMLInputElement);
  input.value = hex;
  input.dispatchEvent(new Event("input", { bubbles: true }));
}
/** One key at a time, each drawn before the next, as a person types. */
async function typeKeys(text: string) {
  for (const key of text) {
    await userEvent.keyboard(key);
    await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
  }
}
const gradient = (id = "color-focus-track") =>
  elementOf(page.getByTestId(id), HTMLElement).style.getPropertyValue("--scale-gradient");

describe("year overview color focus", () => {
  it("keeps a boundary at a color endpoint in a separate hit lane", async () => {
    await render(Harness, {
      glucose: true,
      metricLabel: "Avg glucose",
      initialRange: [70, 180],
      initialBoundaries: [{ value: 180, position: 0.5 }],
    });
    await expect.element(boundarySlider(1, "Avg glucose")).toBeVisible();
    const end = page.getByTestId("color-range-high-handle").element().getBoundingClientRect();
    const boundary = boundarySlider(1, "Avg glucose").element().getBoundingClientRect();
    expect(end.bottom).toBeLessThan(boundary.top);
  });

  it("explains the minimum for an unbounded color range", async () => {
    await render(Harness);
    await page.getByRole("spinbutton", { name: "TDD low color position" }).fill("-1");
    await expect.element(page.getByRole("alert")).toMatchTextContent("at or above 0 U");
  });
  it("shows only the focus window until a color boundary is added", async () => {
    await render(Harness);
    await expect.element(minimumInput()).toHaveValue(0);
    await expect.element(maximumInput()).toHaveValue(500);
    expect(page.getByRole("slider").elements()).toHaveLength(4);
    await expect.element(selected("window")).toMatchTextContent("null");
  });

  it("reuses base steps when only the window changes", async () => {
    const precision = vi.spyOn(Number.prototype, "toPrecision");
    try {
      const screen = await render(Harness);
      await expect.element(maximumInput()).toHaveValue(500);
      const initialConversions = precision.mock.calls.length;
      expect(initialConversions).toBeGreaterThan(1000);

      await minimumInput().fill("10.25");
      await maximumInput().fill("70.75");
      await expect.element(maximumInput()).toHaveValue(70.75);
      // A rebuild costs one call per step, thousands here; a handful come from rounding the next boundary.
      expect(precision.mock.calls.length).toBeLessThan(initialConversions + 100);

      await screen.rerender({ observedMax: 800 });
      await expect.element(maximumSlider()).toHaveAttribute("aria-valuemax", "800");
      await expect.element(minimumInput()).toHaveValue(10.25);
    } finally {
      precision.mockRestore();
    }
  });

  it("spans the ramp across the color range within an outlier-sized axis", async () => {
    await render(Harness);
    await rangeInput("low").fill("10");
    await rangeInput("high").fill("70");

    await expect.element(selected("range")).toMatchTextContent("[10,70]");
    await expect.element(selected("window")).toMatchTextContent("null");
    await expect.element(rangeSlider("low")).toHaveAttribute("aria-valuenow", "10");
    await expect.element(rangeSlider("high")).toHaveAttribute("aria-valuenow", "70");
    await expect.element(rangeSlider("high")).toHaveAttribute("aria-valuemax", "500");
    expect(gradient()).toContain("2.000%");
    expect(gradient()).toContain("14.000%");
  });

  it("places each window value above its own handle", async () => {
    await render(Harness, { initialWindow: [100, 400] });
    const track = elementOf(
      page.getByTestId("color-focus-track"),
      HTMLElement
    ).getBoundingClientRect();
    const min = elementOf(minimumInput(), HTMLInputElement).getBoundingClientRect();
    const max = elementOf(maximumInput(), HTMLInputElement).getBoundingClientRect();
    expect(min.bottom).toBeLessThanOrEqual(track.top);
    expect(min.right).toBeCloseTo(track.left + track.width * 0.2, -1);
    expect(max.left).toBeCloseTo(track.left + track.width * 0.8, -1);
    expect(min.right).toBeLessThanOrEqual(max.left);
  });

  it("adds a boundary that pins the color already there, then warps the ramp when moved", async () => {
    await render(Harness, { initialWindow: [10, 70], initialRange: [10, 70] });
    const before = gradient();
    await addBoundary().click();

    await expect.element(boundaryInput(1)).toHaveValue(40);
    await expect
      .element(selected("boundaries"))
      .toMatchTextContent('[{"value":40,"position":0.5}]');

    await boundaryInput(1).fill("20");
    await expect
      .element(selected("boundaries"))
      .toMatchTextContent('[{"value":20,"position":0.5}]');
    await expect.element(boundarySlider(1)).toHaveAttribute("aria-valuenow", "20");
    expect(gradient()).not.toBe(before);

    await addBoundary().click();
    await expect.element(boundaryInput(2)).toHaveValue(45);
    expect(page.getByRole("slider").elements()).toHaveLength(6);
  });

  it("leaves an automatic window automatic when a boundary is added, so later data is not dimmed", async () => {
    const screen = await render(Harness);
    await addBoundary().click();
    await expect.element(selected("window")).toMatchTextContent("null");
    await expect
      .element(selected("boundaries"))
      .toMatchTextContent('[{"value":250,"position":0.5}]');
    await screen.rerender({ observedMax: 800 });
    await expect.element(maximumInput()).toHaveValue(800);
    await expect.element(boundaryInput(1)).toHaveValue(250);
  });

  it("disables adding a boundary when none fits", async () => {
    await render(Harness, {
      glucose: true,
      metricLabel: "Avg Glucose",
      initialWindow: [100, 102],
      initialBoundaries: [{ value: 101, position: 0.2 }],
    });
    await expect.element(addBoundary()).toBeDisabled();
  });

  it("keeps a boundary between its neighbours, and lets the window move past boundaries", async () => {
    await render(Harness, {
      initialWindow: [10, 70],
      initialBoundaries: [
        { value: 20, position: 0.3 },
        { value: 50, position: 0.6 },
      ],
    });
    for (const value of ["", "50", "60", "0"]) {
      await boundaryInput(1).fill(value);
      await expect.element(boundaryInput(1)).toHaveAttribute("aria-invalid", "true");
    }
    await expect
      .element(selected("boundaries"))
      .toMatchTextContent('[{"value":20,"position":0.3},{"value":50,"position":0.6}]');
    await maximumInput().fill("45");
    await expect.element(selected("window")).toMatchTextContent("[10,45]");
    await expect
      .element(selected("boundaries"))
      .toMatchTextContent('[{"value":20,"position":0.3},{"value":50,"position":0.6}]');
    await expect.element(boundarySlider(2)).toHaveAttribute("aria-valuenow", "50");
  });

  it("removes a boundary and clears the list with the last one", async () => {
    await render(Harness, {
      initialWindow: [10, 70],
      initialBoundaries: [{ value: 20, position: 0.3 }],
    });
    await page.getByRole("button", { name: "Remove TDD color boundary 1" }).click();
    await expect.element(selected("boundaries")).toMatchTextContent("null");
    expect(page.getByRole("slider").elements()).toHaveLength(4);
  });

  it("moves handles by keyboard without crossing or collapsing the window", async () => {
    await render(Harness, { initialWindow: [10, 10.2] });

    elementOf(minimumSlider(), HTMLElement).focus();
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(minimumSlider()).toHaveAttribute("aria-valuenow", "10.1");
    await userEvent.keyboard("{ArrowRight}{End}");
    await expect.element(minimumSlider()).toHaveAttribute("aria-valuenow", "10.1");

    elementOf(maximumSlider(), HTMLElement).focus();
    await userEvent.keyboard("{ArrowLeft}{Home}");
    await expect.element(maximumSlider()).toHaveAttribute("aria-valuenow", "10.2");
    await expect.element(selected("window")).toMatchTextContent("[10.1,10.2]");
  });

  it("drags the upper handle on the color bar at mobile width", async () => {
    const originalSize = [window.innerWidth, window.innerHeight] as const;
    await page.viewport(390, 700);
    try {
      await render(Harness, { initialWindow: [10, 70] });
      const track = page.getByTestId("color-focus-track");
      const bounds = elementOf(track, HTMLElement).getBoundingClientRect();
      expect(bounds.width).toBeGreaterThan(300);

      await page.screenshot({ path: "test-results/color-focus-mobile.png" });
      const focusBounds = maximumSlider().element().getBoundingClientRect();
      const colorBounds = page
        .getByTestId("color-range-high-handle")
        .element()
        .getBoundingClientRect();
      expect(focusBounds.bottom).toBeLessThanOrEqual(colorBounds.top);
      await userEvent.dragAndDrop(maximumSlider(), track, {
        targetPosition: { x: bounds.width * 0.6, y: bounds.height / 2 },
      });

      await expect.element(minimumInput()).toHaveValue(10);
      const maximum = elementOf(maximumInput(), HTMLInputElement).valueAsNumber;
      expect(maximum).toBeGreaterThan(299);
      expect(maximum).toBeLessThan(301);
    } finally {
      await page.viewport(originalSize[0], originalSize[1]);
    }
  });

  it("moves the end colors with the outer dots and leaves the dimming window alone", async () => {
    await render(Harness, { initialWindow: [10, 70], initialRange: [0, 500] });
    const fill = (element: Element) => getComputedStyle(element).backgroundColor;
    const swatch = (end: "low" | "high") =>
      elementOf(page.getByLabelText(`TDD ${end} end color`, { exact: true }), HTMLInputElement)
        .parentElement!;
    await expect.element(page.getByTestId("color-range-low-handle")).toBeVisible();
    expect(fill(page.getByTestId("color-range-low-handle").element())).toBe(fill(swatch("low")));
    expect(fill(page.getByTestId("color-range-high-handle").element())).toBe(fill(swatch("high")));
    const before = gradient();

    const track = page.getByTestId("color-focus-track");
    const bounds = elementOf(track, HTMLElement).getBoundingClientRect();
    await userEvent.dragAndDrop(rangeSlider("low"), track, {
      targetPosition: { x: bounds.width * 0.2, y: bounds.height / 2 },
    });

    const low = elementOf(rangeInput("low"), HTMLInputElement).valueAsNumber;
    expect(low).toBeGreaterThan(90);
    expect(low).toBeLessThan(110);
    await expect.element(selected("window")).toMatchTextContent("[10,70]");
    expect(gradient()).not.toBe(before);
  });

  it("orders the row as the bar does and shows a saved boundary color outside the color range", async () => {
    await render(Harness, {
      initialRange: [100, 300],
      initialBoundaries: [
        { value: 50, position: 0.3, color: "#ff0000" },
        { value: 200, position: 0.5 },
      ],
    });
    const follows = (a: Element, b: Element) =>
      Boolean(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING);
    const outside = boundaryInput(1).element();
    const low = rangeInput("low").element();
    const inside = boundaryInput(2).element();
    const high = rangeInput("high").element();
    expect(follows(outside, low)).toBe(true);
    expect(follows(low, inside)).toBe(true);
    expect(follows(inside, high)).toBe(true);
    const swatch = elementOf(
      page.getByLabelText("TDD color boundary 1 color", { exact: true }),
      HTMLInputElement
    );
    expect(getComputedStyle(swatch.parentElement!).backgroundColor).toBe("rgb(255, 0, 0)");
    await expect.element(addBoundary()).toBeEnabled();
    await addBoundary().click();
    await expect.element(selected("boundaries")).toMatchTextContent('"value":50');
    expect(JSON.parse(selected("boundaries").element().textContent!)).toHaveLength(3);
  });

  it("moves the dimming window without moving the colors", async () => {
    await render(Harness, { initialWindow: [10, 70] });
    const before = gradient();
    await minimumInput().fill("20");
    await expect.element(selected("window")).toMatchTextContent("[20,70]");
    await expect.element(selected("range")).toMatchTextContent("[10,70]");
    expect(gradient()).toBe(before);
  });

  it("lays the controls out in one row on a wide container", async () => {
    const originalSize = [window.innerWidth, window.innerHeight] as const;
    await page.viewport(1400, 700);
    try {
      await render(Harness);
      const reset = elementOf(
        page.getByRole("button", { name: "Reset TDD color scale" }),
        HTMLElement
      ).getBoundingClientRect();
      const track = elementOf(
        page.getByTestId("color-focus-track"),
        HTMLElement
      ).getBoundingClientRect();
      expect(reset.left).toBeGreaterThan(track.right);
      await page.screenshot({ path: "test-results/color-focus-wide.png" });
    } finally {
      await page.viewport(originalSize[0], originalSize[1]);
    }
  });

  it.each(["", "-1", "70", "80", "1e309"])(
    "rejects invalid minimum %j without changing the active colors",
    async (value) => {
      await render(Harness, { initialWindow: [10, 70] });
      await minimumInput().fill(value);
      await expect.element(minimumInput()).toHaveAttribute("aria-invalid", "true");
      await expect.element(page.getByRole("alert")).toBeVisible();
      await expect.element(selected("window")).toMatchTextContent("[10,70]");
      await expect.element(minimumSlider()).toHaveAttribute("aria-valuenow", "10");
    }
  );

  it("rejects a TIR maximum above 100 percent", async () => {
    await render(Harness, {
      metricLabel: "Time in Range",
      unit: "%",
      fixedMax: 100,
      initialWindow: [10, 70],
    });
    await maximumInput("Time in Range").fill("101");
    await expect.element(maximumInput("Time in Range")).toHaveAttribute("aria-invalid", "true");
    await expect.element(page.getByRole("alert")).toMatchTextContent("between 0% and 100%");
    await expect.element(selected("window")).toMatchTextContent("[10,70]");
  });

  it("resets the window and boundaries, clearing an invalid draft", async () => {
    await render(Harness, {
      initialWindow: [10, 70],
      initialBoundaries: [{ value: 20, position: 0.3 }],
    });
    await minimumInput().fill("600");
    await expect.element(page.getByRole("alert")).toBeVisible();
    await page.getByRole("button", { name: "Reset TDD color scale" }).click();
    await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
    await expect.element(minimumInput()).toHaveValue(0);
    await expect.element(maximumInput()).toHaveValue(500);
    await expect.element(selected("window")).toMatchTextContent("null");
    await expect.element(selected("boundaries")).toMatchTextContent("null");
  });

  it("edits glucose in mmol/L while storing mg/dL, the ramp following the color range", async () => {
    await render(Harness, { glucose: true, units: "mmol", metricLabel: "Avg Glucose" });
    await expect.element(minimumInput("Avg Glucose")).toHaveValue(2.2);
    await expect.element(maximumInput("Avg Glucose")).toHaveValue(19.4);
    const before = gradient("glucose-color-track");

    await rangeInput("low", "Avg Glucose").fill("3.9");
    await expect.element(selected("range")).toMatchTextContent("[70,350]");
    expect(gradient("glucose-color-track")).not.toBe(before);

    await addBoundary().click();
    await expect.element(boundaryInput(1, "Avg Glucose")).toHaveValue(11.7);
    await expect.element(selected("range")).toMatchTextContent("[70,350]");
    await expect.element(boundaryInput(1, "Avg Glucose")).toHaveAttribute("step", "0.1");
  });

  it("colors a boundary and an end from the picker", async () => {
    await render(Harness);
    await addBoundary().click();
    pick("TDD color boundary 1 color", "#ff0000");
    await expect.element(selected("boundaries")).toMatchTextContent('"color":"#ff0000"');
    expect(gradient()).toContain("#ff0000");

    pick("TDD high end color", "#00ff00");
    await expect.element(selected("ends")).toMatchTextContent('{"high":"#00ff00"}');
    expect(gradient()).toContain("#00ff00");
  });

  it("puts the add button, the swap button and the unit in the color row, before the high end", async () => {
    await render(Harness, {
      initialWindow: [10, 70],
      initialRange: [10, 70],
      initialBoundaries: [{ value: 20, position: 0.3 }],
    });
    await expect.element(minimumInput()).toBeInTheDocument();
    const add = addBoundary().element();
    const highEnd = rangeInput("high").element();
    // The widest gap is 20 to 70, so the next boundary follows the existing one.
    const row = [boundaryInput(1).element(), add, swap().element(), highEnd];
    for (let i = 1; i < row.length; i++) {
      expect(
        row[i - 1].compareDocumentPosition(row[i]) & Node.DOCUMENT_POSITION_FOLLOWING
      ).toBeTruthy();
    }
    const container = add.parentElement;
    expect(row.every((control) => container?.contains(control))).toBe(true);
    expect(add.textContent).toContain("Color boundary");
    expect(highEnd.parentElement?.textContent).toContain("U");
  });

  it("swaps the end colors of a dose scale and leaves the range and the window", async () => {
    await render(Harness, { initialWindow: [10, 70], initialRange: [20, 60] });
    pick("TDD low end color", "#000000");
    pick("TDD high end color", "#ffffff");
    await swap().click();
    await expect.element(selected("ends")).toMatchTextContent('{"low":"#ffffff","high":"#000000"}');
    await expect.element(selected("window")).toMatchTextContent("[10,70]");
    await expect.element(selected("range")).toMatchTextContent("[20,60]");
  });

  it("swaps the theme's own end colors when none were chosen", async () => {
    await render(Harness);
    await swap().click();
    const ends = JSON.parse(selected("ends").element().textContent!);
    expect(ends.low).toMatch(/^#[0-9a-f]{6}$/);
    expect(ends.high).toMatch(/^#[0-9a-f]{6}$/);
    expect(ends.low).not.toBe(ends.high);
  });

  it("offers no swap on the glucose ramp", async () => {
    await render(Harness, { glucose: true, metricLabel: "Avg Glucose" });
    await expect.element(minimumInput("Avg Glucose")).toBeInTheDocument();
    expect(page.getByRole("button", { name: /Swap/ }).elements()).toHaveLength(0);
  });

  it("sets no upper limit while the upper handle is at the far end", async () => {
    const screen = await render(Harness, { observedMax: 60 });
    await minimumInput().fill("10");
    await expect.element(selected("window")).toMatchTextContent(/^\[10\]$/);
    await expect.element(maximumInput()).toHaveValue(60);
    await expect.element(maximumSlider()).toHaveAttribute("aria-valuetext", "60 U or more");

    await screen.rerender({ observedMax: 90 });
    await expect.element(maximumInput()).toHaveValue(90);
    await expect.element(maximumSlider()).toHaveAttribute("aria-valuenow", "90");
    await expect.element(selected("range")).toMatchTextContent("[0,60]");
  });

  it("sets an upper limit away from the far end, and none again back at it", async () => {
    await render(Harness, { observedMax: 60 });
    await maximumInput().fill("50");
    await expect.element(selected("window")).toMatchTextContent(/^\[0,50\]$/);
    await expect.element(maximumSlider()).toHaveAttribute("aria-valuetext", "50 U");
    elementOf(maximumSlider(), HTMLElement).focus();
    await userEvent.keyboard("{End}");
    await expect.element(selected("window")).toMatchTextContent(/^\[0\]$/);
    await maximumInput().fill("80");
    await expect.element(selected("window")).toMatchTextContent(/^\[0,80\]$/);
  });

  it("keeps the number of a saved window that stands at the far end", async () => {
    await render(Harness, { observedMax: 60, initialWindow: [10, 70] });
    await expect.element(maximumSlider()).toHaveAttribute("aria-valuemax", "70");
    await minimumInput().fill("20");
    await expect.element(selected("window")).toMatchTextContent(/^\[20,70\]$/);
  });

  it("keeps the lower handle in reach when no loaded day is above it", async () => {
    await render(Harness, { observedMax: 40, initialWindow: [50] });
    await expect.element(minimumSlider()).toHaveAttribute("aria-valuenow", "50");
    minimumSlider().element().scrollIntoView();
    const { left, right, top, bottom } = minimumSlider().element().getBoundingClientRect();
    expect(document.elementFromPoint((left + right) / 2, (top + bottom) / 2)).toBe(
      minimumSlider().element()
    );
    elementOf(minimumSlider(), HTMLElement).focus();
    await userEvent.keyboard("{ArrowLeft}");
    await expect.element(selected("window")).toMatchTextContent(/^\[49\.9\]$/);
  });

  it("keeps the far end of a percentage as its number", async () => {
    await render(Harness, { metricLabel: "Time in Range", unit: "%", fixedMax: 100 });
    await minimumInput("Time in Range").fill("70");
    await expect.element(selected("window")).toMatchTextContent(/^\[70,100\]$/);
    await maximumInput("Time in Range").fill("90");
    elementOf(maximumSlider("Time in Range"), HTMLElement).focus();
    await userEvent.keyboard("{End}");
    await expect.element(selected("window")).toMatchTextContent(/^\[70,100\]$/);
  });

  it("keeps the focus while a value typed key by key passes other controls, then sorts the row", async () => {
    await render(Harness, {
      glucose: true,
      units: "mmol",
      metricLabel: "Avg Glucose",
      initialBoundaries: [{ value: 144, position: 0.3 }],
    });
    const input = elementOf(boundaryInput(1, "Avg Glucose"), HTMLInputElement);
    const addFollows = () =>
      Boolean(
        input.compareDocumentPosition(addBoundary().element()) & Node.DOCUMENT_POSITION_FOLLOWING
      );
    expect(addFollows()).toBe(true);
    input.focus();
    input.select();
    await typeKeys("11.5");
    expect(document.activeElement).toBe(input);
    await expect.element(boundaryInput(1, "Avg Glucose")).toHaveValue(11.5);
    expect(JSON.parse(selected("boundaries").element().textContent!)[0].value).toBeCloseTo(207, 0);
    expect(addFollows()).toBe(true);

    input.blur();
    await expect.poll(addFollows).toBe(false);
  });

  it("keeps the focus on the next control of the row when the order changed", async () => {
    await render(Harness, {
      observedMax: 300,
      initialBoundaries: [{ value: 10, position: 0.3 }],
    });
    const low = elementOf(rangeInput("low"), HTMLInputElement);
    low.focus();
    low.select();
    await typeKeys("150");
    await expect.element(selected("range")).toMatchTextContent("[150,300]");
    expect(document.activeElement).toBe(low);
    await userEvent.keyboard("{Tab}");
    const next = document.activeElement;
    expect(low.closest(".flex-wrap")?.contains(next)).toBe(true);
    await new Promise((resolve) => requestAnimationFrame(resolve));
    expect(document.activeElement).toBe(next);
  });

  it("adds boundaries with repeated presses of the same key", async () => {
    await render(Harness);
    elementOf(addBoundary(), HTMLButtonElement).focus();
    for (let count = 1; count <= 3; count++) {
      await userEvent.keyboard("{Enter}");
      await expect.element(boundaryInput(count)).toBeInTheDocument();
      await expect.element(addBoundary()).toHaveFocus();
    }
  });

  it("sorts the row after the click of a press that took the focus nowhere", async () => {
    await render(Harness, { initialBoundaries: [{ value: 100, position: 0.3 }] });
    const input = elementOf(boundaryInput(1), HTMLInputElement);
    const add = elementOf(addBoundary(), HTMLButtonElement);
    const addFollows = () =>
      Boolean(input.compareDocumentPosition(add) & Node.DOCUMENT_POSITION_FOLLOWING);
    expect(addFollows()).toBe(true);
    input.focus();
    input.select();
    await typeKeys("400");
    add.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true }));
    input.blur();
    await new Promise((resolve) => requestAnimationFrame(resolve));
    expect(addFollows()).toBe(true);
    document.body.click();
    await expect.poll(addFollows).toBe(false);
  });

  it("clears chosen colors on reset", async () => {
    await render(Harness);
    pick("TDD low end color", "#123456");
    await expect.element(selected("ends")).toMatchTextContent("#123456");
    await page.getByRole("button", { name: "Reset TDD color scale" }).click();
    await expect.element(selected("ends")).toMatchTextContent("{}");
  });
});
