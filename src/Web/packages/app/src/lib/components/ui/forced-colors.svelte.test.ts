import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { forceColors, markAround, painted, still } from "#lib/test-utils/forced-colors.js";
import FocusHarness from "./FocusHarness.test.svelte";
import MenuHarness from "./MenuHarness.test.svelte";
import SelectedHarness from "./SelectedHarness.test.svelte";

/** Their mark is one pixel wide, or reaches around a part of them only. */
const THIN = ["badge", "scroll-area", "resizable-handle", "input-otp"];

/** Makes the tenth of June 2020 today, or a day that no control asks about. */
const setToday = (on: boolean) => vi.setSystemTime(new Date(2020, 5, on ? 10 : 20, 12));

/** Each control of a harness by its name, with what shows its focus. */
const controls = () =>
  [...document.querySelectorAll<HTMLElement>("[data-testid]")]
    .filter((holder) => !holder.dataset.testid!.startsWith("__vitest"))
    .map((holder): [name: string, control: HTMLElement, marked: HTMLElement] => {
      const { testid, within, around } = holder.dataset;
      const control = within ? holder.querySelector<HTMLElement>(within) : holder;
      if (!control) throw new Error(`No ${within} in ${testid}`);
      return [testid!, control, around ? control.closest<HTMLElement>(around)! : control];
    });

describe("with forced colors", () => {
  const original = [window.innerWidth, window.innerHeight] as const;

  beforeEach(async () => {
    document.head.append(still);
    await page.viewport(700, 1800);
  });
  afterEach(async () => {
    still.remove();
    vi.useRealTimers();
    document.documentElement.classList.remove("dark");
    await forceColors(false);
    await page.viewport(...original);
  });

  it("the keyboard focus is painted around each shared control, and around no other", async () => {
    await forceColors("light");
    await render(FocusHarness);
    // A focus that a script gives is the keyboard's when a key came last.
    await userEvent.keyboard("{Shift}");
    (document.activeElement as HTMLElement).blur();
    const unfocused = await painted();

    const weak: Record<string, number> = {};
    for (const [name, control, marked] of controls()) {
      control.focus();
      expect(document.activeElement, name).toBe(control);
      const mark = markAround(marked, unfocused, await painted());
      if (mark < (THIN.includes(name) ? 0.4 : 1.2)) weak[name] = mark;
    }

    expect(controls().length).toBeGreaterThan(35);
    expect(Object.entries(weak).map(String)).toEqual([]);
  }, 60_000);

  it("adds no outline to the ring of other colors", async () => {
    await render(FocusHarness);
    await userEvent.keyboard("{Shift}");

    const outlined = controls()
      .filter(([, control, marked]) => {
        control.focus();
        const { outlineStyle, outlineWidth } = getComputedStyle(marked);
        return outlineStyle !== "none" && outlineWidth !== "0px";
      })
      .map(([name]) => name);

    expect(outlined).toEqual(["tabs-trigger strip", "tabs-trigger", "badge", "scroll-area"]);
  });

  it.each(["dropdown", "context", "select", "command"] as const)(
    "the item that the arrow keys reach is painted apart in a %s menu",
    async (kind) => {
      await forceColors("light");
      await render(MenuHarness, { kind });
      if (kind === "context") await page.getByText("Open").click({ button: "right" });
      else if (kind === "command") (document.querySelector("input") as HTMLElement).focus();
      else {
        (document.querySelector("[data-slot$=trigger]") as HTMLElement).focus();
        await userEvent.keyboard("{Enter}");
      }
      await expect.element(page.getByText("First")).toBeVisible();
      if (kind === "context") await userEvent.keyboard("{ArrowDown}");

      const items = [
        ...document.querySelectorAll(
          "[data-slot$=-item]:not([role=group]), [data-slot$=sub-trigger]"
        ),
      ];
      expect(items.length).toBeGreaterThanOrEqual(2);
      for (const item of items.slice(1)) {
        const before = await painted();
        await userEvent.keyboard("{ArrowDown}");
        const after = await painted();
        expect(markAround(item, before, after), item.textContent!).toBeGreaterThan(1.5);
      }
    }
  );

  it.each([
    ["light", "light"],
    ["light", "dark"],
    ["dark", "light"],
    ["dark", "dark"],
  ] as const)(
    "a selected control differs from one that is not, %s palette, %s theme",
    async (palette, theme) => {
      document.documentElement.classList.toggle("dark", theme === "dark");
      await forceColors(palette);
      setToday(false);
      const { rerender } = await render(SelectedHarness, { on: false });
      await expect.element(page.getByRole("checkbox")).toBeVisible();
      const off = await painted();
      const boxes = controls().map(([, control]) => control.getBoundingClientRect());
      setToday(true);
      await rerender({ on: true });
      await expect.element(page.getByRole("checkbox")).toBeChecked();
      const on = await painted();

      expect(controls().length).toBeGreaterThan(30);
      const same = controls()
        .filter(([, control], i) => markAround(control, off, on, { reach: 0, was: boxes[i] }) < 0.2)
        .map(([name]) => name);
      expect(same.map(String)).toEqual([]);
    }
  );

  it.each([
    ["calendar-day today", "calendar-day"],
    ["range-calendar-day today", "range-calendar-day 10"],
    ["glucose-picker-cell today", "glucose-picker-cell selected"],
  ])("%s has another mark than the chosen %s", async (today, chosen) => {
    await forceColors("light");
    setToday(true);
    await render(SelectedHarness, { on: true });
    await expect.element(page.getByRole("checkbox")).toBeChecked();

    const lowerLine = (name: string) => {
      const [, day] = controls().find(([of]) => of === name)!;
      return getComputedStyle(day).borderBottom;
    };
    expect(lowerLine(today)).toMatch(/^2px dashed/);
    expect(lowerLine(chosen)).toMatch(/^3px solid/);
  });

  it("the mark of a selected control is not there with other colors", async () => {
    setToday(true);
    await render(SelectedHarness, { on: true });
    await expect.element(page.getByRole("checkbox")).toBeChecked();

    const marked = controls()
      .filter(([, control]) => {
        const {
          borderBottomWidth: width,
          borderBottomStyle,
          outlineStyle,
        } = getComputedStyle(control);
        return (
          width === "3px" ||
          (width === "2px" && borderBottomStyle === "dashed") ||
          outlineStyle !== "none"
        );
      })
      .map(([name]) => name);
    expect(marked).toEqual([]);
  });
});
