import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { getLocalTimeZone, today } from "@internationalized/date";
import { page as pageState } from "$app/state";

const url = vi.hoisted(() => ({
  params: undefined as unknown as { days?: number; from?: string; to?: string },
}));

vi.mock("sveltekit-search-params", async () => {
  const { reactiveFields } = await import("#lib/test-stubs/reactive-fields.svelte.js");
  url.params = reactiveFields<{ days?: number; from?: string; to?: string }>({
    days: undefined,
    from: undefined,
    to: undefined,
  });
  return { queryParameters: () => url.params };
});

vi.mock("#lib/api/generated/metadatas.generated.remote.js", () => ({
  getV4ApiLimits: () => remoteQuery(() => undefined),
}));

import DateRangePicker from "./date-range-picker.svelte";

const segment = (name: RegExp) => page.getByRole("radio", { name });

describe("DateRangePicker presets", () => {
  beforeEach(() => {
    url.params.days = 7;
    url.params.from = "2020-01-01";
    url.params.to = "2020-01-07";
  });

  it("names each segment by its visible label", async () => {
    await render(DateRangePicker);

    await expect.element(segment(/^7d\s*, last 7 days$/)).toBeInTheDocument();
    await expect.element(segment(/^1d\s*, today$/)).toBeInTheDocument();
  });

  it("keeps the selected segment and starts the range again from today when it is clicked again", async () => {
    await render(DateRangePicker);
    await expect.element(segment(/^7d/)).toHaveAttribute("data-state", "on");

    await segment(/^7d/).click();

    await expect.element(segment(/^7d/)).toHaveAttribute("data-state", "on");
    const end = today(getLocalTimeZone());
    expect(url.params.days).toBe(7);
    expect(url.params.to).toBe(end.toString());
    expect(url.params.from).toBe(end.subtract({ days: 6 }).toString());
  });

  it("moves to another range when another segment is clicked", async () => {
    await render(DateRangePicker);

    await segment(/^30d/).click();

    await expect.element(segment(/^30d/)).toHaveAttribute("data-state", "on");
    await expect.element(segment(/^7d/)).toHaveAttribute("data-state", "off");
    expect(url.params.days).toBe(30);
  });

  describe("for a viewer whose date differs from the patient's", () => {
    beforeEach(() => {
      vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2026, 2, 15, 10, 30) });
    });
    afterEach(() => {
      vi.useRealTimers();
      pageState.data = {};
    });

    it.each([
      ["Pacific/Kiritimati", "2026-03-14", "2026-03-16"],
      ["Pacific/Niue", "2026-03-12", "2026-03-14"],
    ])("ends a preset on the patient's today in %s", async (zone, from, to) => {
      pageState.data = { reportTimeZone: zone };
      const onDateChange = vi.fn();
      await render(DateRangePicker, { onDateChange });

      await segment(/^3d/).click();

      expect(url.params).toMatchObject({ days: 3, from, to });
      expect(onDateChange).toHaveBeenLastCalledWith({ days: 3, from, to });
    });
  });
});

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
    Object.assign(url.params, { days: undefined, from: "2026-03-10", to: "2026-03-12" });
    await render(DateRangePicker);
    await page.getByRole("button", { name: /Mar/ }).click();

    await vi.waitFor(() =>
      expect(
        [...document.querySelectorAll("[data-bits-day][data-today]")].map((day) =>
          day.getAttribute("data-value")
        )
      ).toEqual([today])
    );
  });
});
