import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { restingStyle } from "#lib/test-stubs/resting-style.js";
import { page as pageState } from "$app/state";
import {
  WrappedArchetype,
  WrappedChapter,
  WrappedSlideKind,
  WrappedUnavailableReason,
  WrappedUnit,
  type WrappedAvailability,
  type WrappedStory,
} from "@nocturne/api-client";

const requests = vi.hoisted(() => ({
  availability: vi.fn(),
  story: vi.fn(),
  updateStatus: vi.fn(),
}));
vi.mock("#lib/api/generated/coachMarks.generated.remote.js", () => ({
  updateStatus: (arg: unknown) => requests.updateStatus(arg),
}));
vi.mock("#lib/api/generated/wrappeds.generated.remote.js", () => ({
  getAvailability: () => createQueryResource(() => requests.availability()),
  getStory: (params: { year: number }) => createQueryResource(() => requests.story(params)),
}));
vi.mock("water-ui", async () => {
  const fake = await import("#lib/test-stubs/Watercolour.test-stub.svelte");
  return { mountPlayer: fake.mountPlayer, AvatarWash: fake.default };
});
vi.mock("#lib/components/wrapped/engine/horizon-wash.js", () => ({ horizonScene: () => "{}" }));
vi.mock("#lib/api/generated/wrappedLinks.generated.remote.js", () => ({
  getLinks: () => remoteQuery(() => ({ links: [] })),
  getSnapshot: () => remoteQuery(() => ({})),
}));
vi.mock("#lib/api/wrapped-links.remote.js", async () => {
  const { form } = await import("$app/server");
  return { createWrappedLink: form("unchecked", () => ({})) };
});

import Page from "./+page.svelte";
import { createQueryResource, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { words } from "#lib/test-utils/words.js";
import { dayMonthYearText, parseIsoDate } from "#lib/components/wrapped/slides/story-format.js";

const open: WrappedAvailability = {
  available: true,
  year: 2026,
  final: true,
  from: "2025-12-01",
  to: "2026-11-30",
  opensOn: "2026-12-01",
  closesOn: "2027-01-31",
};

function story(unit: WrappedUnit): WrappedStory {
  return {
    year: 2026,
    final: true,
    from: "2025-12-01",
    to: "2026-11-30",
    timeZone: "Australia/Sydney",
    unit,
    hour12: false,
    rangeLowMgdl: 70,
    rangeHighMgdl: 180,
    dots: Array.from({ length: 40 }, (_, i) => ({
      day: Math.floor(i / 4),
      minute: (i % 4) * 360,
      mgdl: 90 + i,
    })),
    days: Array.from({ length: 10 }, (_, i) => ({
      day: i,
      date: `2025-12-${String(i + 1).padStart(2, "0")}`,
      tirPercent: 80,
      full: false,
      coverage: 1,
    })),
    runtimeSeconds: 60,
    slides: [
      {
        kind: WrappedSlideKind.Cover,
        chapter: WrappedChapter.Cover,
        seconds: 10,
        cover: { chapters: [WrappedChapter.Numbers, WrappedChapter.Odd] },
      },
      {
        kind: WrappedSlideKind.Readings,
        chapter: WrappedChapter.Numbers,
        seconds: 7,
        readings: { count: 104812 },
      },
      {
        kind: WrappedSlideKind.Favourite,
        chapter: WrappedChapter.Odd,
        seconds: 8,
        favourite: { value: unit === WrappedUnit.Mgdl ? 101 : 5.6, times: 2210 },
      },
      {
        kind: WrappedSlideKind.Coda,
        chapter: WrappedChapter.Coda,
        seconds: 30,
        coda: { tirPercent: 72, readings: 104812, headlines: [WrappedSlideKind.Favourite] },
      },
    ],
  };
}

/** Cover, the Numbers card, readings, the Odd card, then the favourite number. */
async function toFavourite() {
  for (let i = 0; i < 4; i++) await userEvent.keyboard("{ArrowRight}");
}

/** The colour a CSS colour paints, as sRGB bytes with alpha. */
function painted(colour: string): [number, number, number, number] {
  const ink = document.createElement("canvas").getContext("2d", { willReadFrequently: true })!;
  ink.fillStyle = colour;
  ink.fillRect(0, 0, 1, 1);
  const [r, g, b, a] = ink.getImageData(0, 0, 1, 1).data;
  return [r!, g!, b!, a!];
}

function luminance([r, g, b]: readonly number[]): number {
  const [lr, lg, lb] = [r!, g!, b!].map((c) => {
    const v = c / 255;
    return v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * lr! + 0.7152 * lg! + 0.0722 * lb!;
}

/** The WCAG contrast of a control's words on its own background, which must be opaque, at rest. */
async function ownContrast(el: Element): Promise<number> {
  const style = await restingStyle(el);
  const back = painted(style.backgroundColor);
  expect(back[3], "an opaque background").toBe(255);
  const [a, b] = [luminance(painted(style.color)), luminance(back)].sort((x, y) => y - x);
  return (a! + 0.05) / (b! + 0.05);
}

beforeEach(() => {
  pageState.data = {};
  requests.availability.mockReset();
  requests.story.mockReset();
  requests.availability.mockResolvedValue(open);
  requests.updateStatus.mockReset().mockResolvedValue(undefined);
});

describe("wrapped page", () => {
  it("opens the story on the cover, then plays the first slides", async () => {
    requests.story.mockResolvedValue(story(WrappedUnit.Mmol));
    await render(Page);

    await expect.element(page.getByText("Your story plays by itself.")).toBeVisible();
    expect(requests.story).toHaveBeenCalledWith({ year: 2026 });

    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByRole("heading", { name: "The year in numbers" })).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByText("glucose readings")).toBeVisible();
  });

  it("keeps the announcement that the review is ready as seen, once", async () => {
    requests.story.mockResolvedValue(story(WrappedUnit.Mmol));
    await render(Page);
    await expect.element(page.getByText("Your story plays by itself.")).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByRole("heading", { name: "The year in numbers" })).toBeVisible();
    expect(requests.updateStatus).toHaveBeenCalledExactlyOnceWith({
      key: "wrapped.announce.2026",
      request: { status: "completed" },
    });
  });

  it("writes glucose in mmol/L for an mmol/L story", async () => {
    requests.story.mockResolvedValue(story(WrappedUnit.Mmol));
    await render(Page);
    await expect.element(page.getByText("Your story plays by itself.")).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByText(words("3.9 and 10.0 mmol/L"))).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByText("5.6 mmol/L")).toBeVisible();
  });

  it("writes glucose in mg/dL for an mg/dL story", async () => {
    requests.story.mockResolvedValue(story(WrappedUnit.Mgdl));
    await render(Page);
    await expect.element(page.getByText("Your story plays by itself.")).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByText(words("70 and 180 mg/dL"))).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByText("101 mg/dL")).toBeVisible();
  });

  it("ends on the card with the headline numbers", async () => {
    requests.story.mockResolvedValue(story(WrappedUnit.Mmol));
    await render(Page);
    await expect.element(page.getByText("Your story plays by itself.")).toBeVisible();

    await toFavourite();
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByRole("article", { name: "Your 2026 card" })).toBeVisible();
    await expect.element(page.getByText("72%")).toBeVisible();
    await expect.element(page.getByText("Favorite number")).toBeVisible();
  });

  it.each([360, 412])(
    "shows every row of the card and readable actions on a %i px phone",
    async (width) => {
      await page.viewport(width, 800);
      try {
        pageState.data = { effectivePermissions: ["reports.read", "sharing.manage"] };
        const full = story(WrappedUnit.Mmol);
        const odd = full.slides!.filter((slide) => slide.chapter === WrappedChapter.Odd);
        full.slides = [
          ...full.slides!.filter(
            (slide) => slide.chapter !== WrappedChapter.Odd && slide.kind !== WrappedSlideKind.Coda
          ),
          ...odd,
          {
            kind: WrappedSlideKind.Teacup,
            chapter: WrappedChapter.Odd,
            seconds: 8,
            teacup: { millilitres: 14.1 },
          },
          {
            kind: WrappedSlideKind.Steps,
            chapter: WrappedChapter.Odd,
            seconds: 8,
            steps: { total: 2_345_678 },
          },
          {
            kind: WrappedSlideKind.Coda,
            chapter: WrappedChapter.Coda,
            seconds: 30,
            coda: {
              tirPercent: 72,
              readings: 104812,
              archetype: WrappedArchetype.NightOwl,
              headlines: [
                WrappedSlideKind.Favourite,
                WrappedSlideKind.Teacup,
                WrappedSlideKind.Steps,
              ],
            },
          },
        ];
        requests.story.mockResolvedValue(full);
        await render(Page);
        await expect.element(page.getByText("Your story plays by itself.")).toBeVisible();

        const card = page.getByRole("article", { name: "Your 2026 card" });
        for (let i = 0; i < 12 && !card.query(); i++) await userEvent.keyboard("{ArrowRight}");
        await expect.element(card).toBeVisible();
        const year = page.getByRole("button", { name: "Share your whole year" });
        await expect.element(year).toBeVisible();

        const box = card.element().getBoundingClientRect();
        const rows = [...card.element().querySelectorAll("dl > div")];
        expect(rows.map((row) => row.querySelector("dt")?.textContent)).toEqual([
          "Readings",
          "Time in range",
          "Favorite number",
          "Insulin",
          "Steps",
        ]);
        for (const row of rows)
          expect(row.getBoundingClientRect().bottom, row.textContent ?? "").toBeLessThanOrEqual(
            box.bottom
          );
        expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(width);

        for (const button of [page.getByRole("button", { name: "Share your card" }), year]) {
          expect(await ownContrast(button.element())).toBeGreaterThanOrEqual(4.5);
        }
      } finally {
        await page.viewport(414, 896);
      }
    }
  );

  it("says when the review is not open, and does not ask for a story", async () => {
    requests.availability.mockResolvedValue({
      ...open,
      available: false,
      reason: WrappedUnavailableReason.NotInWindow,
    });
    await render(Page);

    await expect
      .element(page.getByRole("heading", { name: "Your year in review is not open" }))
      .toBeVisible();
    await expect.element(page.getByRole("link", { name: "Back to the dashboard" })).toBeVisible();
    const from = dayMonthYearText(parseIsoDate("2025-12-01"));
    const to = dayMonthYearText(parseIsoDate("2026-11-30"));
    await expect.element(page.getByText(`It shows your data from ${from} to ${to}.`)).toBeVisible();
    expect(requests.story).not.toHaveBeenCalled();
    expect(requests.updateStatus).not.toHaveBeenCalled();
  });

  it("says when there is not enough data", async () => {
    requests.availability.mockResolvedValue({
      ...open,
      available: false,
      reason: WrappedUnavailableReason.NotEnoughData,
    });
    await render(Page);

    await expect
      .element(page.getByRole("heading", { name: "Not enough data for a year in review" }))
      .toBeVisible();
  });

  it("says when the reader sees only the last 24 hours", async () => {
    requests.availability.mockResolvedValue({
      ...open,
      available: false,
      reason: WrappedUnavailableReason.HistoryLimited,
    });
    await render(Page);

    await expect
      .element(page.getByRole("heading", { name: "Your access shows only the last 24 hours" }))
      .toBeVisible();
  });

  it("shows the reason a story came back refused", async () => {
    requests.story.mockResolvedValue({
      year: 2026,
      reason: WrappedUnavailableReason.NotEnoughData,
    });
    await render(Page);

    await expect
      .element(page.getByRole("heading", { name: "Not enough data for a year in review" }))
      .toBeVisible();
  });

  it("asks again when Try again is pressed after a failed load", async () => {
    requests.availability.mockRejectedValueOnce(new Error("offline"));
    requests.story.mockResolvedValue(story(WrappedUnit.Mmol));
    await render(Page);

    await expect
      .element(page.getByRole("heading", { name: "Could not load your year in review" }))
      .toBeVisible();
    await page.getByRole("button", { name: "Try again" }).click();

    await expect.element(page.getByText("Your story plays by itself.")).toBeVisible();
    expect(requests.availability).toHaveBeenCalledTimes(2);
    expect(requests.story).toHaveBeenCalledWith({ year: 2026 });
  });

  it("names the dates the data must come from", async () => {
    requests.availability.mockResolvedValue({
      ...open,
      available: false,
      reason: WrappedUnavailableReason.NotEnoughData,
    });
    await render(Page);

    const from = dayMonthYearText(parseIsoDate("2025-12-01"));
    const to = dayMonthYearText(parseIsoDate("2026-11-30"));
    await expect
      .element(page.getByText(`glucose readings from ${from} to ${to}.`, { exact: false }))
      .toBeVisible();
  });

  it("names each slide for a screen reader by what it shows", async () => {
    requests.story.mockResolvedValue(story(WrappedUnit.Mmol));
    await render(Page);
    await expect.element(page.getByText("Your story plays by itself.")).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByRole("region", { name: "Your readings" })).toBeVisible();
    await expect.element(page.getByText("Slide 3 of 6: Your readings")).toBeInTheDocument();
  });
});
