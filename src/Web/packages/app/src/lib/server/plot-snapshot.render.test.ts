import { describe, expect, it, vi } from "vitest";
import { Window } from "happy-dom";
import { transformChartData } from "@nocturne/charts/core";
import { PLOT_SIZE_COOKIE } from "#lib/components/dashboard/glucose-chart/plot-size.js";
import { renderPlotSnapshot } from "./plot-snapshot";

// The server renders the plot outside a SvelteKit page, where reading `page` throws.
vi.mock("$app/state", () => ({
  page: new Proxy(
    {},
    {
      get: () => {
        throw new TypeError("page is read outside a SvelteKit render");
      },
    }
  ),
}));

const now = Date.UTC(2026, 9, 26, 12, 0, 0);

const snapshot = () =>
  renderPlotSnapshot({
    chartData: transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData: Array.from({ length: 36 }, (_, i) => ({
        time: now - i * 5 * 60 * 1000,
        sgv: 120,
      })),
      thresholds: { low: 70, high: 180, veryLow: 54, veryHigh: 250 },
    }),
    nowMs: now,
    lookbackHours: 3,
    predictions: false,
    cookies: { get: (name) => (name === PLOT_SIZE_COOKIE ? "638x450x1" : undefined) },
    preferenceLayers: [],
  });

describe("renderPlotSnapshot", () => {
  it("draws the plot", () => {
    expect(snapshot()).toMatch(/<svg width="638" height="450"/);
  });

  it("hydrates as one {@html} block: no empty comment among its top-level nodes", () => {
    const window = new Window();
    const parsed = new window.DOMParser().parseFromString(
      `<template>${snapshot()}</template>`,
      "text/html"
    );
    const template = parsed.querySelector("template") as unknown as HTMLTemplateElement;

    const emptyComments = [...template.content.childNodes].filter(
      (node) => node.nodeType === 8 && (node as Comment).data === ""
    );
    expect(emptyComments).toHaveLength(0);
  });
});
