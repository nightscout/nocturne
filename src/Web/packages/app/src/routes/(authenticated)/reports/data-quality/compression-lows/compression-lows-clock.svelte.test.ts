import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import type { Component } from "svelte";
import { page as pageState } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
/** 02:00 on 15 March in Kathmandu, whose clock reads no other zone's minutes. */
const low = Date.parse("2026-03-14T20:15:00Z");
const from = low - 3 * HOUR;

const answers = vi.hoisted(() => ({ suggestion: null as unknown, chart: null as unknown }));
vi.mock("#lib/api/generated/compressionLows.generated.remote.js", () => ({
  getSuggestions: () => remoteQuery(() => [answers.suggestion]),
  getSuggestion: () =>
    remoteQuery(() => ({
      suggestion: answers.suggestion,
      entries: [{ mills: from }, { mills: from + 6 * HOUR }],
    })),
  reviewSuggestions: remoteCommand(() => ({})),
  triggerDetection: remoteCommand(() => ({})),
}));
vi.mock("#lib/api/chart-data.remote.js", () => ({
  getChartData: () => remoteQuery(() => answers.chart),
}));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: () => remoteQuery(() => null),
  getPredictionStatus: () => remoteQuery(() => ({ available: false })),
}));

import { transformChartData } from "@nocturne/charts/core";
import { timeFormat } from "#lib/stores/appearance-store.svelte.js";
import RecordZone from "#lib/test-stubs/RecordZone.test-stub.svelte";
import CompressionLowsPage from "./+page.svelte";

beforeEach(() => {
  timeFormat.current = "24";
  pageState.data = {
    effectivePermissions: ["glucose.readwrite"],
    reportTimeZone: "Asia/Kathmandu",
    user: {},
  };
  answers.suggestion = {
    id: "22222222-2222-2222-2222-222222222222",
    nightOf: "2026-03-14",
    startMills: low,
    endMills: low + 45 * MINUTE,
    confidenceBand: "High",
    status: "Pending",
  };
  answers.chart = transformChartData({
    maxBasalRate: 0,
    maxIob: 0,
    minIob: 0,
    maxCob: 0,
    glucoseData: Array.from({ length: 73 }, (_, i) => ({ time: from + i * 5 * MINUTE, sgv: 120 })),
  });
});
afterEach(() => {
  timeFormat.current = "12";
  pageState.data = {};
});

it("shows one time for a night's low in the list, the chart and the range, on the patient's clock", async () => {
  await page.viewport(1280, 900);
  // No zone from outside: the page must name it.
  await render(RecordZone, {
    component: CompressionLowsPage as Component<Record<string, unknown>>,
    given: {},
  });

  await expect
    .element(page.getByText("Dates and times are in the Asia/Kathmandu time zone."))
    .toBeVisible();
  await expect.element(page.getByRole("button", { name: /02:00 - 02:45/ })).toBeVisible();
  await expect
    .element(page.getByText("Selected range").element().parentElement!)
    .toMatchTextContent(/02:00 - 02:45/);

  const hours = () =>
    Array.from(
      document.querySelectorAll(".placement-bottom text"),
      (t) => t.textContent ?? ""
    ).filter((t) => /^\d\d$/.test(t));
  await expect.poll(hours).toEqual(expect.arrayContaining(["00", "02", "04"]));
});
