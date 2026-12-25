import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { cdp, page, userEvent } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  millimetresToPx,
  paperContentWidthMm,
  type PrintOrientation,
} from "#lib/components/reports/print/paper.js";
import { resetWatercolour } from "#lib/test-stubs/watercolour-deferral.svelte.js";
import Harness from "./ReportsLayoutHarness.test.svelte";
import LandscapeReport from "./LandscapeReport.test.svelte";

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

afterEach(async () => {
  vi.restoreAllMocks();
  resetWatercolour();
  await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
});

describe("the sheet a report prints on", () => {
  it.each<[PrintOrientation, string, typeof LandscapeReport | undefined]>([
    ["portrait", "auto", undefined],
    ["landscape", "report-landscape", LandscapeReport],
  ])("is %s, through the page named %s", async (orientation, name, report) => {
    let width = 0;
    const print = vi.spyOn(window, "print").mockImplementation(() => {
      width = document.querySelector("[data-report-root]")!.getBoundingClientRect().width;
    });
    await render(Harness, { report });
    await expect.element(page.getByText(report ? "Wide report" : "Report body")).toBeVisible();

    await userEvent.keyboard("{Control>}p{/Control}");
    await vi.waitFor(() => expect(print).toHaveBeenCalledOnce());
    expect(width).toBeCloseTo(millimetresToPx(paperContentWidthMm(orientation)), 0);

    await cdp().send("Emulation.setEmulatedMedia", { media: "print" });
    expect(getComputedStyle(document.body).getPropertyValue("page")).toBe(name);
  });
});
