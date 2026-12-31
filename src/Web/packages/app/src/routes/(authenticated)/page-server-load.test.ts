import { afterEach, describe, expect, it, vi } from "vitest";
import type { DocumentPulse } from "#lib/utils/served-with-document.js";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const { renderPlotSnapshot, summary } = vi.hoisted(() => ({
  renderPlotSnapshot: vi.fn(() => "<svg></svg>"),
  summary: { reads: 0, error: null as Error | null, pending: false, answer: null as object | null },
}));
vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => {
    summary.reads++;
    if (summary.pending) return pendingQuery();
    return summary.error
      ? remoteQueryError(summary.error)
      : remoteQuery(() => summary.answer ?? { current: { mills: 1_000, sgv: 104 } });
  },
}));
vi.mock("#lib/server/plot-snapshot.js", () => ({ renderPlotSnapshot, hasPlotSize: () => true }));

const { ApiException } = await import("@nocturne/api-client");
const { load } = await import("./+page.server");
const { load: layoutLoad } = await import("../+layout.server");

type LoadEvent = Parameters<typeof load>[0];

const cookies = { get: () => undefined };
const getUISettings = vi.fn(async () => ({ features: { display: { focusHours: 6 } } }));
const getStatus = vi.fn(async () => ({ available: true }));
const periods = { today: {}, lastDay: { entryCount: 288 }, last90Days: { entryCount: 9 } };
const getMultiPeriodStatistics = vi.fn(async (): Promise<typeof periods> => periods);
const settingsClients = {
  uiSettings: { getUISettings },
  predictions: { getStatus },
  statistics: { getMultiPeriodStatistics },
};

function runLoad(
  getDashboardChartData: ReturnType<typeof vi.fn>,
  isAuthenticated = true,
  isDataRequest = false,
  viewer: { isShareHost?: boolean; isGuestSession?: boolean } = {},
  preferences?: string,
  plotSize?: string
) {
  vi.stubEnv("BASE_DOMAIN", "nocturne.run");
  return load({
    locals: {
      apiClient: { chartData: { getDashboardChartData }, ...settingsClients },
      isAuthenticated,
      isShareHost: false,
      ...viewer,
    },
    request: new Request("https://sleepy.nocturne.run/", {
      headers: { host: "sleepy.nocturne.run" },
    }),
    parent: async () => ({ tenantless: false, baseDomain: "nocturne.run", dashboardSlugs: [] }),
    cookies: {
      get: (name: string) =>
        ({ "nocturne-prefs": preferences, "nocturne-plot-size": plotSize })[name],
    },
    isDataRequest,
  } as unknown as LoadEvent) as Promise<{
    plotSnapshot: string | null;
    wideWindow: boolean;
    initialUiSettings: unknown;
    initialPredictionsAvailable: boolean | null;
    firstReading: { sgv: number } | null;
    firstSummary: { current: unknown } | null;
    servedAt: number | null;
    initialChartData: unknown;
    streamedChartData: Promise<unknown> | null;
    statistics: unknown;
    pulse: DocumentPulse | null;
  }>;
}

describe("dashboard page load", () => {
  it("draws the snapshot with the layers the root layout hands the client", async () => {
    vi.stubEnv("BASE_DOMAIN", "nocturne.run");
    const memberCookies = {
      get: (name: string) =>
        name === "nocturne-prefs"
          ? encodeURIComponent(JSON.stringify({ colorTheme: "mono" }))
          : undefined,
    };
    const locals = {
      apiClient: {
        chartData: { getDashboardChartData: vi.fn().mockResolvedValue({}) },
        status: { getStatus: async () => ({ tenantSlug: null }) },
        myPermissions: { getMyPermissions: async () => ({ scopes: [], limitTo24Hours: false }) },
        ...settingsClients,
      },
      user: { preferences: { glucoseUnits: "mmol" }, defaultGlucoseUnits: "mg/dl" },
      isAuthenticated: true,
      isShareHost: false,
      isGuestSession: false,
    };
    const request = new Request("https://sleepy.nocturne.run/", {
      headers: { host: "sleepy.nocturne.run" },
    });

    await load({
      locals,
      request,
      parent: async () => ({}),
      cookies: memberCookies,
      isDataRequest: false,
    } as unknown as LoadEvent);
    const layout = (await layoutLoad({
      locals,
      request,
      cookies: memberCookies,
      depends: vi.fn(),
      url: new URL(request.url),
      untrack: <T>(read: () => T) => read(),
    } as unknown as Parameters<typeof layoutLoad>[0])) as { displayPreferences: unknown[] };

    const [{ preferenceLayers }] = renderPlotSnapshot.mock.calls[0] as unknown as [
      { preferenceLayers: unknown[] },
    ];
    expect(layout.displayPreferences.length).toBeGreaterThan(1);
    expect(preferenceLayers).toEqual(layout.displayPreferences);
  });

  afterEach(() => {
    vi.unstubAllEnvs();
    renderPlotSnapshot.mockClear();
    getUISettings.mockClear();
    getStatus.mockClear();
    getMultiPeriodStatistics.mockClear();
    summary.reads = 0;
    summary.error = null;
    summary.pending = false;
    summary.answer = null;
  });

  it("hands a document the current reading", async () => {
    const data = await runLoad(vi.fn().mockResolvedValue({}));

    expect(data.firstReading).toMatchObject({ sgv: 104 });
  });

  it("hands a document the summary the reading came with, for the pills", async () => {
    const data = await runLoad(vi.fn().mockResolvedValue({}));

    expect(data.firstSummary).toMatchObject({ current: { sgv: 104 } });
  });

  it("does not hold the page back for a chart slower than the reading", async () => {
    let answer: (data: object) => void = () => {};
    const data = await runLoad(vi.fn(() => new Promise((resolve) => (answer = resolve))));
    expect(data.initialChartData).toBeNull();
    expect(data.plotSnapshot).toBeNull();

    answer({});

    expect(await data.streamedChartData).toMatchObject({ glucoseData: [] });
  });

  it("dates a document that shows a summary, with or without a reading", async () => {
    summary.answer = { iob: 2 };
    const data = await runLoad(vi.fn().mockResolvedValue({}));

    expect(data.firstReading).toBeNull();
    expect(data.firstSummary).toEqual({ iob: 2 });
    expect(data.servedAt).toBeCloseTo(Date.now(), -4);
  });

  it("does not hold the page back for settings that are slow to come", async () => {
    vi.useFakeTimers();
    getUISettings.mockImplementationOnce(() => new Promise(() => {}));
    try {
      const loading = runLoad(vi.fn().mockResolvedValue({}));
      await vi.advanceTimersByTimeAsync(1500);

      expect(await loading).toMatchObject({
        initialUiSettings: null,
        initialPredictionsAvailable: true,
        plotSnapshot: null,
      });
    } finally {
      vi.useRealTimers();
    }
  });

  it("keeps the settings when only the prediction status is slow", async () => {
    vi.useFakeTimers();
    getStatus.mockImplementationOnce(() => new Promise(() => {}));
    try {
      const loading = runLoad(vi.fn().mockResolvedValue({}));
      await vi.advanceTimersByTimeAsync(1500);

      expect(await loading).toMatchObject({
        initialUiSettings: { features: { display: { focusHours: 6 } } },
        initialPredictionsAvailable: null,
        plotSnapshot: null,
      });
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([
    ["a guest", false, { isGuestSession: true }],
    ["a share host", false, { isShareHost: true }],
    ["a client navigation's data request", true, {}],
  ])("reads no statistics for %s", async (_name, isDataRequest, viewer) => {
    const data = await runLoad(vi.fn().mockResolvedValue({}), true, isDataRequest, viewer);

    expect(data.statistics).toBeNull();
    expect(getMultiPeriodStatistics).not.toHaveBeenCalled();
  });

  it.each([
    [403, 0],
    [500, 1],
  ])("logs a statistics read refused with %i %i times", async (status, times) => {
    const log = vi.spyOn(console, "error").mockImplementation(() => {});
    getMultiPeriodStatistics.mockRejectedValueOnce(
      new ApiException("refused", status, "", {}, undefined)
    );

    expect((await runLoad(vi.fn().mockResolvedValue({}))).statistics).toBeNull();
    expect(log).toHaveBeenCalledTimes(times);
    log.mockRestore();
  });

  it("waits for the chart where there is no reading to show", async () => {
    let answer: (data: object) => void = () => {};
    const loading = runLoad(
      vi.fn(() => new Promise((resolve) => (answer = resolve))),
      true,
      false,
      { isShareHost: true }
    );
    setTimeout(() => answer({}), 20);
    const data = await loading;

    expect(data.initialChartData).not.toBeNull();
    expect(data.streamedChartData).toBeNull();
  });

  it("hands the statistics tiles the periods they show", async () => {
    const data = await runLoad(vi.fn().mockResolvedValue({}));

    expect(data.statistics).toEqual({
      lastDay: { entryCount: 288 },
      last90Days: { entryCount: 9 },
    });
  });

  it("sends statistics slower than the reading behind the page", async () => {
    let answer: (value: typeof periods) => void = () => {};
    getMultiPeriodStatistics.mockImplementationOnce(
      () => new Promise((resolve) => (answer = resolve))
    );
    const data = await runLoad(vi.fn().mockResolvedValue({}));
    expect(data.statistics).toBeInstanceOf(Promise);

    answer(periods);

    expect(await data.statistics).toMatchObject({ lastDay: { entryCount: 288 } });
  });

  it.each(["chart", "statistics"] as const)(
    "sends a pulse until all that is read behind the page is, the %s last",
    async (last) => {
      const answer: Record<"chart" | "statistics", () => void> = {
        chart: () => {},
        statistics: () => {},
      };
      getMultiPeriodStatistics.mockImplementationOnce(
        () => new Promise((resolve) => (answer.statistics = () => resolve(periods)))
      );
      const data = await runLoad(
        vi.fn(() => new Promise((resolve) => (answer.chart = () => resolve({}))))
      );
      const ended = vi.fn();
      void data.pulse?.next.then(ended);

      answer[last === "chart" ? "statistics" : "chart"]();
      await new Promise((resolve) => setTimeout(resolve, 20));
      expect(ended).not.toHaveBeenCalled();

      answer[last]();
      await vi.waitFor(() => expect(ended).toHaveBeenCalledExactlyOnceWith(null));
    }
  );

  it("sends no pulse with a document that brings all of it", async () => {
    expect((await runLoad(vi.fn().mockResolvedValue({}))).pulse).toBeNull();
  });

  it.each([
    ["a grid without a tile that shows them", { dashboardTopWidgets: ["clock"] }],
    ["the Nightscout theme, which has no grid", { colorTheme: "nightscout" }],
  ])("reads no statistics for %s", async (_name, preferences) => {
    const prefs = encodeURIComponent(JSON.stringify(preferences));
    const data = await runLoad(vi.fn().mockResolvedValue({}), true, false, {}, prefs);

    expect(data.statistics).toBeNull();
    expect(getMultiPeriodStatistics).not.toHaveBeenCalled();
  });

  it("still loads the page when the current reading cannot be read", async () => {
    vi.spyOn(console, "error").mockImplementationOnce(() => {});
    summary.error = new Error("no glucose.read");

    const data = await runLoad(vi.fn().mockResolvedValue({}));

    expect(data.firstReading).toBeNull();
    expect(data.plotSnapshot).toBe("<svg></svg>");
  });

  it("does not hold the page back for a current reading that is slow to come", async () => {
    vi.useFakeTimers();
    summary.pending = true;
    try {
      const loading = runLoad(vi.fn().mockResolvedValue({}));
      await vi.advanceTimersByTimeAsync(1500);

      expect((await loading).firstReading).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([
    ["a share host", false, { isShareHost: true }],
    ["a client navigation's data request", true, {}],
  ])("does not read the current reading for %s", async (_name, isDataRequest, viewer) => {
    const data = await runLoad(vi.fn().mockResolvedValue({}), true, isDataRequest, viewer);

    expect(data.firstReading).toBeNull();
    expect(summary.reads).toBe(0);
  });

  it("hands a document the tenant's chart settings and draws the snapshot with them", async () => {
    const data = await runLoad(vi.fn().mockResolvedValue({}));

    expect(data.initialUiSettings).toEqual({ features: { display: { focusHours: 6 } } });
    expect(data.initialPredictionsAvailable).toBe(true);
    expect(renderPlotSnapshot).toHaveBeenCalledWith(
      expect.objectContaining({ lookbackHours: 6, predictions: true })
    );
  });

  it("leaves a client navigation's chart settings to the client's queries", async () => {
    const data = await runLoad(vi.fn().mockResolvedValue({}), true, true);

    expect(getUISettings).not.toHaveBeenCalled();
    expect(getStatus).not.toHaveBeenCalled();
    expect(data.initialUiSettings).toBeNull();
  });

  it("renders the plot snapshot into a document request", async () => {
    const data = await runLoad(vi.fn().mockResolvedValue({}));

    expect(data.plotSnapshot).toBe("<svg></svg>");
    expect(renderPlotSnapshot).toHaveBeenCalledOnce();
  });

  it.each([
    ["a share host", { isShareHost: true }],
    ["a guest session", { isGuestSession: true }],
  ])("renders no plot snapshot for %s", async (_name, viewer) => {
    const data = await runLoad(vi.fn().mockResolvedValue({}), true, false, viewer);

    expect(data.plotSnapshot).toBeNull();
    expect(renderPlotSnapshot).not.toHaveBeenCalled();
  });

  it("renders no plot snapshot for a client navigation's data request", async () => {
    const data = await runLoad(vi.fn().mockResolvedValue({}), true, true);

    expect(data.plotSnapshot).toBeNull();
    expect(renderPlotSnapshot).not.toHaveBeenCalled();
  });

  it("asks only for the reachable tenants when a tenantless host picks a landing", async () => {
    vi.stubEnv("BASE_DOMAIN", "nocturne.run");
    const getMyTenants = vi.fn().mockResolvedValue([{ slug: "sleepy", displayName: "Sleepy" }]);

    const landing = load({
      locals: { apiClient: { myTenants: { getMyTenants } } },
      request: new Request("https://nocturne.run/", { headers: { host: "nocturne.run" } }),
      parent: async () => ({ tenantless: true, baseDomain: "nocturne.run", dashboardSlugs: [] }),
    } as unknown as LoadEvent);

    await expect(landing).rejects.toMatchObject({
      status: 303,
      location: "https://sleepy.nocturne.run/",
    });
    expect(getMyTenants).toHaveBeenCalledWith(true);
  });

  it("asks once for 48 hours of chart data, without the heart-rate and step series", async () => {
    const getDashboardChartData = vi.fn().mockResolvedValue({});

    await runLoad(getDashboardChartData);

    expect(getDashboardChartData).toHaveBeenCalledOnce();
    const [start, end, , healthSeries] = getDashboardChartData.mock.calls[0];
    expect(end - start).toBe(48 * 60 * 60 * 1000);
    expect(healthSeries).toBe(false);
  });

  it("does not rerun the layout loads through parent() on a tenant host", async () => {
    vi.stubEnv("BASE_DOMAIN", "nocturne.run");
    const parent = vi.fn();

    await load({
      locals: {
        apiClient: {
          chartData: { getDashboardChartData: vi.fn().mockResolvedValue({}) },
          ...settingsClients,
        },
        isAuthenticated: true,
      },
      request: new Request("https://sleepy.nocturne.run/", {
        headers: { host: "sleepy.nocturne.run" },
      }),
      parent,
      cookies,
    } as unknown as LoadEvent);

    expect(parent).not.toHaveBeenCalled();
  });

  it.each([
    ["1130x450x0x1", true],
    ["370x400x1x0", false],
    [undefined, false],
  ])("tells how wide the window of the last visit was: %s", async (size, wide) => {
    const page = await runLoad(vi.fn().mockResolvedValue({}), true, false, {}, undefined, size);

    expect(page.wideWindow).toBe(wide);
  });

  it("asks for no chart data for a viewer the layout redirects to sign-in", async () => {
    const getDashboardChartData = vi.fn().mockResolvedValue({});

    await runLoad(getDashboardChartData, false);

    expect(getDashboardChartData).not.toHaveBeenCalled();
  });
});
