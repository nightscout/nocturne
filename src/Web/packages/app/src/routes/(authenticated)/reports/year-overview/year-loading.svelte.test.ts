import { beforeEach, afterEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import type { DailySummaryResponse, GriTimelineResponse } from "@nocturne/api-client";

const requests = vi.hoisted(() => ({
  metadata: vi.fn(),
  daily: vi.fn(),
  gri: vi.fn(),
}));
vi.mock("#lib/api/generated/dataOverviews.generated.remote.js", () => ({
  getAvailableYears: () => createQueryResource(() => requests.metadata()),
  getYearSummary: (params: { year: number }) =>
    createQueryResource(async () => {
      const [dailySummary, griTimeline] = await Promise.all([
        requests.daily(params),
        requests.gri(params),
      ]);
      return { dailySummary, griTimeline };
    }),
}));
vi.mock("#lib/components/reports/year-overview/YearHeatmap.svelte", async () => ({
  default: (await import("#lib/components/reports/year-overview/YearHeatmap.test-stub.svelte"))
    .default,
}));
vi.mock("#lib/components/reports/year-overview/HeatmapLegend.svelte", async () => ({
  default: (await import("#lib/components/reports/year-overview/Empty.test-stub.svelte")).default,
}));
vi.mock("#lib/components/reports/GlycemicRiskIndexChart.svelte", async () => ({
  default: (await import("#lib/components/reports/year-overview/Empty.test-stub.svelte")).default,
}));

const visited = vi.hoisted(() => ({ urls: [] as string[] }));
vi.mock("$app/navigation", async (original) => ({
  ...(await original<typeof import("$app/navigation")>()),
  goto: (url: string) => {
    visited.urls.push(url);
    return Promise.resolve();
  },
}));

const excluded = vi.hoisted(() => ({
  asked: [] as string[],
  answer: (() => ({ minutes: 90, periods: 1 })) as () => { minutes: number; periods: number },
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getExcludedTime: ({ startDate }: { startDate: string }) => {
    excluded.asked.push(startDate);
    return createQueryResource(async () => excluded.answer());
  },
}));

import { page as pageState } from "$app/state";
import Harness from "./YearOverview.test-harness.svelte";
import { openDocument, silentPulse } from "#lib/test-utils/document-pulse.js";
import { openingKey, type PageOpening } from "#lib/reports/opening.js";
import { ARRIVAL_LIMIT_MS } from "#lib/utils/served-with-document.js";
import { createQueryResource } from "#lib/test-stubs/remote-resource.js";

let intersect: IntersectionObserverCallback;
beforeEach(() => {
  vi.useFakeTimers({ toFake: ["Date"], now: new Date(2025, 5, 1) });
  requests.metadata.mockReset();
  requests.metadata.mockResolvedValue({
    years: [2023, 2024, 2025],
    availableDataSources: ["vendor-a"],
  });
  requests.daily.mockReset();
  requests.gri.mockReset();
  vi.stubGlobal(
    "IntersectionObserver",
    class {
      constructor(callback: IntersectionObserverCallback) {
        intersect = callback;
      }
      observe() {}
      unobserve() {}
      disconnect() {}
    }
  );
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function enter(...years: number[]) {
  const entries = years.map((year) => ({
    isIntersecting: true,
    target: document.querySelector(`[data-year="${year}"]`)!,
  })) as IntersectionObserverEntry[];
  intersect(entries, {} as IntersectionObserver);
}

describe("year overview page loading", () => {
  describe("the note of excluded time", () => {
    beforeEach(() => {
      excluded.asked = [];
      excluded.answer = () => ({ minutes: 90, periods: 1 });
      pageState.data = { effectivePermissions: ["glucose.read"], reportTimeZone: "UTC" };
      requests.metadata.mockResolvedValue({ years: [2024, 2025], availableDataSources: [] });
      requests.daily.mockResolvedValue({ days: [] });
      requests.gri.mockResolvedValue({ periods: [] });
      return () => (pageState.data = {});
    });

    it("asks for each year with data", async () => {
      await render(Harness);

      await vi.waitFor(() =>
        expect(excluded.asked).toEqual(["2025-01-01T00:00:00.000Z", "2024-01-01T00:00:00.000Z"])
      );
    });

    it("stops the print when it cannot be read, also where Print came before the years", async () => {
      let discover!: () => void;
      const years = { years: [2025], availableDataSources: [] };
      requests.metadata.mockImplementation(
        () => new Promise((resolve) => (discover = () => resolve(years)))
      );
      excluded.answer = () => {
        throw new Error("down");
      };
      const failed = vi.fn((event: PromiseRejectionEvent) => event.preventDefault());
      window.addEventListener("unhandledrejection", failed);
      try {
        await render(Harness);
        await vi.waitFor(() => expect(requests.metadata).toHaveBeenCalledOnce());
        await page.getByRole("button", { name: "Prepare print" }).click();
        discover();

        await vi.waitFor(() => expect(failed).toHaveBeenCalled());
        await expect.element(page.getByTestId("print-ready")).toMatchTextContent("false");
      } finally {
        window.removeEventListener("unhandledrejection", failed);
      }
    });
  });

  it.each([
    [["*"], "/reports/day-in-review?date=2025-02-03"],
    [
      ["glucose.read", "reports.read"],
      "/reports/readings?from=2025-02-03&to=2025-02-03&isDefault=false",
    ],
  ])("opens a day on a page that a viewer with %j can load", async (effectivePermissions, url) => {
    pageState.data = { user: {}, effectivePermissions };
    visited.urls = [];
    requests.metadata.mockResolvedValue({ years: [2025], availableDataSources: [] });
    try {
      await render(Harness);

      await page.getByRole("button", { name: "Open a day of 2025" }).click();

      expect(visited.urls).toEqual([url]);
    } finally {
      pageState.data = {};
    }
  });

  it("colours the heatmaps on the band edges the API served", async () => {
    requests.metadata.mockResolvedValue({
      years: [2025],
      availableDataSources: [],
      thresholds: { veryLow: 50, low: 63, high: 140, veryHigh: 260 },
    });
    await render(Harness);

    await expect.element(page.getByTestId("bands-2025")).toMatchTextContent("50,63,140,260");
  });

  it.each([[[]], [[2024, 2025]]])("prints sideways, with the years %j", async (years) => {
    requests.metadata.mockResolvedValue({ years, availableDataSources: [] });
    requests.daily.mockResolvedValue({ days: [] });
    requests.gri.mockResolvedValue({ periods: [] });
    await render(Harness);

    await vi.waitFor(() => expect(requests.metadata).toHaveBeenCalled());
    await expect.element(page.getByTestId("print-orientation")).toHaveTextContent("landscape");
  });

  it("asks for the current year before the list of years arrives", async () => {
    requests.metadata.mockImplementation(() => new Promise(() => {}));
    requests.daily.mockImplementation(() => new Promise(() => {}));
    await render(Harness);

    await vi.waitFor(() => expect(requests.daily).toHaveBeenCalledOnce());
    expect(requests.daily.mock.calls[0][0].year).toBe(2025);
  });

  it("loads the newest year with data when the current year has none", async () => {
    requests.metadata.mockResolvedValue({ years: [2023, 2024], availableDataSources: [] });
    requests.daily.mockImplementation(async ({ year }: { year: number }) => ({
      days: year === 2025 ? [] : [{ date: `${year}-01-01`, totalCarbs: 45 }],
    }));
    requests.gri.mockResolvedValue({ periods: [] });
    await render(Harness);

    await expect.element(page.getByTestId("year-2024")).toMatchTextContent("2024-01-01");
    expect(requests.daily.mock.calls.map((call) => call[0].year)).toEqual([2025, 2024]);
    expect(document.querySelector("[data-year='2025']")).toBeNull();
  });

  it("waits for metadata when Print is clicked before discovery finishes", async () => {
    let discover!: (response: { years: number[]; availableDataSources: string[] }) => void;
    requests.metadata.mockImplementation(
      () =>
        new Promise((resolve) => {
          discover = resolve;
        })
    );
    requests.daily.mockResolvedValue({ days: [] });
    requests.gri.mockResolvedValue({ periods: [] });
    await render(Harness);
    await vi.waitFor(() => expect(requests.metadata).toHaveBeenCalledOnce());
    await page.getByRole("button", { name: "Prepare print" }).click();
    expect(requests.metadata).toHaveBeenCalledOnce();
    discover({ years: [2025], availableDataSources: [] });
    await expect.element(page.getByTestId("print-ready")).toMatchTextContent("true");
    expect(requests.daily).toHaveBeenCalledOnce();
  });

  it("locks source filters until printing finishes its layout wait", async () => {
    let settle!: () => void;
    requests.daily.mockResolvedValue({ days: [] });
    requests.gri.mockResolvedValue({ periods: [] });
    await render(Harness, {
      props: {
        settle: () =>
          new Promise<void>((resolve) => {
            settle = resolve;
          }),
      },
    });
    const sources = page.getByRole("button", { name: "All data sources" });
    await expect.element(sources).not.toBeDisabled();
    await page.getByRole("button", { name: "Prepare print" }).click();
    await vi.waitFor(() => expect(settle).toBeDefined());
    await expect.element(sources).toBeDisabled();
    settle();
    await expect.element(page.getByTestId("print-ready")).toMatchTextContent("true");
    await expect.element(sources).not.toBeDisabled();
  });
  it("finishes the newest year before loading another visible year", async () => {
    let finishDaily!: (response: DailySummaryResponse) => void;
    let finishGri!: (response: GriTimelineResponse) => void;
    requests.daily.mockImplementation(
      () =>
        new Promise<DailySummaryResponse>((resolve) => {
          finishDaily = resolve;
        })
    );
    requests.gri.mockImplementation(
      () =>
        new Promise<GriTimelineResponse>((resolve) => {
          finishGri = resolve;
        })
    );
    await render(Harness);
    await vi.waitFor(() => expect(requests.daily).toHaveBeenCalledOnce());
    expect(requests.gri).toHaveBeenCalledOnce();
    enter(2023, 2024, 2025);
    expect(requests.daily).toHaveBeenCalledOnce();
    finishDaily({
      days: [
        {
          date: "2025-01-01",
          totalCarbs: 45,
          totalBasalUnits: 18,
          totalDailyDose: 32,
        },
      ],
    });
    enter(2024, 2023);
    expect(requests.daily).toHaveBeenCalledOnce();
    finishGri({ periods: [] });
    await expect.element(page.getByTestId("year-2025")).toMatchTextContent('"totalCarbs":45');
    await vi.waitFor(() => expect(document.querySelector("[data-year='2024']")).not.toBeNull());
    await new Promise((resolve) => setTimeout(resolve, 0));
    enter(2023, 2024);
    await vi.waitFor(() => expect(requests.daily).toHaveBeenCalledTimes(2));
    expect(requests.daily.mock.calls[1][0].year).toBe(2024);
    finishDaily({ days: [] });
    finishGri({ periods: [] });
  });

  it("loads deferred years before the report is ready to print", async () => {
    requests.daily.mockImplementation(async ({ year }: { year: number }) => ({
      days: [{ date: `${year}-01-01`, totalCarbs: 45 }],
    }));
    requests.gri.mockResolvedValue({ periods: [] });
    await render(Harness);
    await expect.element(page.getByTestId("year-2025")).toMatchTextContent("2025-01-01");
    expect(requests.daily).toHaveBeenCalledOnce();
    await page.getByRole("button", { name: "Prepare print" }).click();
    await expect.element(page.getByTestId("print-ready")).toMatchTextContent("true");
    expect(requests.daily.mock.calls.map((call) => call[0].year)).toEqual([2025, 2024, 2023]);
    await expect.element(page.getByTestId("year-2023")).toMatchTextContent('"totalCarbs":45');
  });

  describe("with the reads the server sent", () => {
    const years = { years: [2024, 2025], availableDataSources: ["vendor-a"] };
    const summary = {
      dailySummary: { days: [{ date: "2025-02-02", totalCarbs: 45 }] },
      griTimeline: { periods: [] },
    };
    const sent = ({
      year = 2025,
      servedAt = Date.now(),
      answers = [Promise.resolve(years), Promise.resolve(summary)] as Promise<unknown>[],
      pulse = silentPulse,
    } = {}): PageOpening => ({
      servedAt,
      pulse,
      answers: {
        [openingKey("getAvailableYears")]: answers[0],
        [openingKey("getYearSummary", { year })]: answers[1],
      },
    });
    beforeEach(() => {
      requests.daily.mockResolvedValue({ days: [{ date: "2025-03-03" }] });
      requests.gri.mockResolvedValue({ periods: [] });
    });

    it("shows them without asking for them", async () => {
      await render(Harness, { props: { opening: sent() } });

      await expect.element(page.getByTestId("year-2025")).toMatchTextContent("2025-02-02");
      await expect
        .element(page.getByRole("button", { name: "All data sources" }))
        .not.toBeDisabled();
      expect(requests.metadata).not.toHaveBeenCalled();
      expect(requests.daily).not.toHaveBeenCalled();
    });

    it("asks again when the page is opened again", async () => {
      const opening = sent();
      const first = await render(Harness, { props: { opening } });
      await expect.element(page.getByTestId("year-2025")).toMatchTextContent("2025-02-02");
      await first.unmount();
      await render(Harness, { props: { opening } });

      await expect.element(page.getByTestId("year-2025")).toMatchTextContent("2025-03-03");
      expect(requests.metadata).toHaveBeenCalledOnce();
    });

    it.each<[string, () => Parameters<typeof sent>[0]]>([
      [
        "the server could not read them",
        () => ({ answers: [Promise.resolve(null), Promise.resolve(null)] }),
      ],
      ["the server's year is another", () => ({ year: 2026 })],
      ["the document is an old one", () => ({ servedAt: Date.now() - 3_600_000 })],
    ])("asks itself when %s", async (_, change) => {
      await render(Harness, { props: { opening: sent(change()) } });

      await expect.element(page.getByTestId("year-2025")).toMatchTextContent("2025-03-03");
      expect(requests.daily).toHaveBeenCalledOnce();
      expect(requests.daily.mock.calls[0][0].year).toBe(2025);
    });

    it("waits as long as the server says that it still reads them", async () => {
      vi.useFakeTimers({
        toFake: ["Date", "setTimeout", "clearTimeout"],
        now: new Date(2025, 5, 1),
      });
      const { pulse, outlastLimit } = openDocument();
      const arrive: ((value: unknown) => void)[] = [];
      const answers = [0, 1].map((i) => new Promise((resolve) => (arrive[i] = resolve)));
      await render(Harness, { props: { opening: sent({ answers, pulse }) } });
      await outlastLimit();
      vi.useRealTimers();

      arrive[0](years);
      arrive[1](summary);

      await expect.element(page.getByTestId("year-2025")).toMatchTextContent("2025-02-02");
      expect(requests.metadata).not.toHaveBeenCalled();
      expect(requests.daily).not.toHaveBeenCalled();
    });

    it("asks itself when the document was cut off", async () => {
      vi.useFakeTimers({
        toFake: ["Date", "setTimeout", "clearTimeout"],
        now: new Date(2025, 5, 1),
      });
      await render(Harness, {
        props: { opening: sent({ answers: [new Promise(() => {}), new Promise(() => {})] }) },
      });
      await vi.advanceTimersByTimeAsync(ARRIVAL_LIMIT_MS + 100);
      vi.useRealTimers();

      await expect.element(page.getByTestId("year-2025")).toMatchTextContent("2025-03-03");
    });
  });
});
