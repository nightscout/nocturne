import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import ScheduleView from "./ScheduleView.svelte";

/** The texts of the row of a time block, under the header row. */
const shownIn = (index: number) =>
  page
    .getByRole("row")
    .nth(index + 1)
    .getByRole("cell")
    .elements()
    .map((cell) => cell.textContent?.trim());

// The units persist to localStorage, which later test files in the browser run share.
afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("ScheduleView, read only", () => {
  it.each([
    ["mg/dl", "mg/dL", ["00:00", "99", "126"]],
    ["mmol", "mmol/L", ["00:00", "5.5", "7"]],
  ] as const)("shows the stored low and high in %s", async (units, unit, shown) => {
    glucoseUnits.current = units;
    await render(ScheduleView, {
      title: "Target range",
      unit,
      entries: [{ time: "00:00", low: 99, high: 126 }],
      sourceUnits: "mg/dl",
    });

    await expect.element(page.getByRole("table")).toBeVisible();
    expect(shownIn(0)).toEqual(shown);
  });

  it("shows a stored zero as 0 and a missing value as a dash", async () => {
    await render(ScheduleView, {
      title: "Basal rates",
      unit: "U/hr",
      entries: [{ time: "00:00", value: 0 }, { time: "06:00" }],
    });

    await expect.element(page.getByRole("table")).toBeVisible();
    expect([shownIn(0), shownIn(1)]).toEqual([
      ["00:00", "0"],
      ["06:00", "–"],
    ]);
  });
});

describe("ScheduleView, edited", () => {
  const night = { time: "00:00", value: 0.8 };
  const morning = { time: "06:00", value: 1.1 };
  const evening = { time: "18:00", value: 0.9 };

  async function edit() {
    const onchange = vi.fn();
    await render(ScheduleView, {
      title: "Basal rates",
      unit: "U/hr",
      entries: [night, morning, evening],
      onchange,
    });
    await expect.element(page.getByRole("table")).toBeVisible();
    return onchange;
  }

  const block = (index: number) => page.getByRole("row").nth(index + 1);
  const rate = (time: string) => page.getByRole("spinbutton", { name: `Basal rates from ${time}` });

  it("changes the value of the block it was typed in", async () => {
    const onchange = await edit();

    await userEvent.fill(rate("06:00"), "1.25");
    await userEvent.tab();

    await expect
      .poll(() => onchange.mock.calls)
      .toEqual([[[night, { time: "06:00", value: 1.25 }, evening]]]);
  });

  it("changes the start of the block it was typed in", async () => {
    const onchange = await edit();

    const start = block(1).element().querySelector('input[type="time"]')!;
    await userEvent.fill(page.elementLocator(start), "07:30");
    await userEvent.tab();

    await expect
      .poll(() => onchange.mock.calls)
      .toEqual([[[night, { time: "07:30", value: 1.1 }, evening]]]);
  });

  it("removes the block whose button was pressed", async () => {
    const onchange = await edit();

    await block(2).getByRole("button").click();

    await expect.poll(() => onchange.mock.calls).toEqual([[[night, morning]]]);
  });

  it("makes a cleared value blank, not zero", async () => {
    const onchange = await edit();

    await userEvent.clear(rate("06:00"));
    await userEvent.tab();

    await expect
      .poll(() => onchange.mock.calls)
      .toStrictEqual([[[night, { time: "06:00", value: undefined }, evening]]]);
  });
});
