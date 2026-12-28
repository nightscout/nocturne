import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import DateSpanField from "./DateSpanField.svelte";

describe("the today mark, for a viewer whose date differs from the patient's", () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2026, 2, 15, 10, 30) });
  });
  afterEach(() => {
    vi.useRealTimers();
    pageState.data = {};
  });

  it.each([
    ["Pacific/Kiritimati", "2026-03-16"],
    ["Pacific/Niue", "2026-03-14"],
  ])("is on the patient's today in %s", async (reportTimeZone, today) => {
    pageState.data = { reportTimeZone };
    await render(DateSpanField, {
      value: { from: "2026-03-10", to: "2026-03-12" },
      onchange: () => {},
      placeholder: "Select dates",
      label: "Dates",
    });
    await page.getByRole("button", { name: /Dates/ }).click();

    await vi.waitFor(() =>
      expect(
        [...document.querySelectorAll("[data-bits-day][data-today]")].map((day) =>
          day.getAttribute("data-value")
        )
      ).toEqual([today])
    );
  });
});
