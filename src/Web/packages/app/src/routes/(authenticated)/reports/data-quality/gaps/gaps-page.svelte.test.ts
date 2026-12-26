import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import type { GlucoseGapsReport } from "#lib/api/index.js";
import { contextQuery } from "#lib/test-stubs/remote-resource.js";
import { formatDateTimeCompact } from "#lib/utils/formatting.js";

const resource = vi.hoisted(() => ({ answer: null as unknown }));

vi.mock("#lib/api/reports.remote.js", () => ({ getGlucoseGapsReport: vi.fn() }));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ dateRangeInput: {} }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  contextResource: () => contextQuery(() => resource.answer),
}));

import GapsPage from "./+page.svelte";

const HOUR = 3_600_000;
const NOON = Date.UTC(2026, 4, 3, 12);

const show = async (report: Partial<GlucoseGapsReport>) => {
  resource.answer = {
    lateAfterMinutes: 12,
    coverageNowPercent: 99.5,
    coverageAtTheTimePercent: 87.2,
    notKnown: [],
    gaps: [],
    ...report,
  };
  await render(GapsPage, {});
};

const row = (nth: number) => page.getByRole("row").nth(nth);

describe("gaps and late data page", () => {
  it("shows both coverage figures and the limit the server used", async () => {
    await show({});

    await expect.element(page.getByText("87.2")).toBeVisible();
    await expect.element(page.getByText("99.5")).toBeVisible();
    await expect.element(page.getByText(/more than 12 minutes after/)).toBeVisible();
    await expect.element(page.getByText("There are no gaps in this period.")).toBeVisible();
    await expect.element(page.getByText(/is known from/)).not.toBeInTheDocument();
  });

  it("says when a gap was filled, that one is open, and that one runs up to now", async () => {
    await show({
      gaps: [
        {
          startMills: NOON + 9 * HOUR,
          endMills: NOON + 10 * HOUR,
          durationMinutes: 60,
          ongoing: true,
        },
        { startMills: NOON + 5 * HOUR, endMills: NOON + 7 * HOUR, durationMinutes: 120 },
        {
          startMills: NOON,
          endMills: NOON + 3 * HOUR,
          durationMinutes: 180,
          filledAtMills: NOON + 4 * HOUR,
        },
      ],
    });

    await expect.element(row(1)).toMatchTextContent(/Now\s*1h\s*Not filled/);
    await expect.element(row(2)).toMatchTextContent(formatDateTimeCompact(NOON + 7 * HOUR));
    await expect.element(row(2)).toMatchTextContent(/2h\s*Not filled/);
    await expect.element(row(3)).toMatchTextContent(formatDateTimeCompact(NOON + 4 * HOUR));
    await expect.element(row(3)).not.toMatchTextContent("Not filled");
  });

  it("says from when the coverage at the time is known, and what else is left out", async () => {
    await show({
      knownFromMills: NOON,
      notKnown: [{ startMills: NOON + 48 * HOUR, endMills: NOON + 96 * HOUR }],
    });

    await expect
      .element(page.getByText(`is known from ${formatDateTimeCompact(NOON)}`))
      .toBeVisible();
    await expect
      .element(page.getByRole("listitem"))
      .toMatchTextContent(formatDateTimeCompact(NOON + 96 * HOUR));
  });

  it("gives no figure for the time when every reading was imported", async () => {
    await show({ coverageAtTheTimePercent: null as unknown as undefined });

    await expect.element(page.getByRole("img", { name: "Not known" })).toBeVisible();
    await expect.element(page.getByText(/were imported/)).toBeVisible();
    await expect.element(page.getByText("99.5")).toBeVisible();
  });

  it("says so when there are no readings", async () => {
    await show({ coverageNowPercent: undefined, coverageAtTheTimePercent: undefined });

    await expect
      .element(page.getByText("There are no glucose readings in this period."))
      .toBeVisible();
    await expect.element(page.getByText("Coverage now")).not.toBeInTheDocument();
  });

  it("shows a long list in parts", async () => {
    await show({
      gaps: Array.from({ length: 60 }, (_, i) => ({
        startMills: NOON - i * HOUR,
        endMills: NOON - i * HOUR + HOUR / 2,
        durationMinutes: 30,
      })),
    });

    await expect.poll(() => page.getByRole("row").elements().length).toBe(51);
    await page.getByRole("button", { name: "Show more gaps" }).click();
    await expect.poll(() => page.getByRole("row").elements().length).toBe(61);
    await expect
      .element(page.getByRole("button", { name: "Show more gaps" }))
      .not.toBeInTheDocument();
  });
});
