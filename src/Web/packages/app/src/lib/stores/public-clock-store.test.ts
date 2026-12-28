import { describe, it, expect, vi, beforeEach } from "vitest";

const getGlucose = vi.fn();
const screens: string[] = [];
const getClockAlerts = vi.fn();
const acknowledgeClockAlert = vi.fn();
const snoozeClockAlert = vi.fn();
const getClockFaceData = vi.fn();
const getClockFaceChart = vi.fn();
vi.mock("#lib/api/browser-clients.js", () => ({
  clockFacesClient: (screen: string) => {
    screens.push(screen);
    return { getGlucose };
  },
  clockFaceAlertsClient: () => ({ getClockAlerts, acknowledgeClockAlert, snoozeClockAlert }),
  clockFaceDataClient: () => ({ getClockFaceData, getClockFaceChart }),
}));

const { ClockFaceAlertsClient, ClockFaceDataClient, ClockFacesClient } =
  await import("@nocturne/api-client");
const { clockScreenId } = await import("./clock-screen-id");
const { PublicClockStore } = await import("./public-clock-store.svelte");
const { serverTime } = await import("./server-clock.svelte");
const { FACE_NOT_FOUND_CODE, MISSING_AFTER_MS, MISSING_POLL_INTERVAL_MS, isFaceNotFound } =
  await import("./clock-face-not-found.js");

const MILLS = Date.UTC(2026, 11, 31, 14, 5);

async function storeOf(readings: unknown[]) {
  getGlucose.mockResolvedValue(readings);
  const store = new PublicClockStore("clock-id");
  await store.start();
  store.stop();
  return store;
}

it("polls at an interval of its own, so pages that load together drift apart", async () => {
  vi.useFakeTimers();
  try {
    getGlucose.mockResolvedValue([]);
    const pollsIn = async (random: number, ms: number) => {
      vi.spyOn(Math, "random").mockReturnValue(random);
      const store = new PublicClockStore("clock-id");
      await store.start();
      getGlucose.mockClear();
      await vi.advanceTimersByTimeAsync(ms);
      store.stop();
      return getGlucose.mock.calls.length;
    };

    expect(await pollsIn(0, 25_000)).toBe(1);
    expect(await pollsIn(0.9, 25_000)).toBe(0);
    expect(await pollsIn(0.9, 35_000)).toBe(1);
  } finally {
    vi.useRealTimers();
  }
});

it("polls as this tab's screen", async () => {
  await storeOf([]);

  expect(screens.at(-1)).toBe(clockScreenId());
});

/** A page whose visibility the test sets, as the Page Visibility API reports it. */
class FakeDocument extends EventTarget {
  visibilityState: DocumentVisibilityState = "visible";

  show(state: DocumentVisibilityState) {
    this.visibilityState = state;
    this.dispatchEvent(new Event("visibilitychange"));
  }
}

let page: FakeDocument;

beforeEach(() => {
  vi.stubGlobal("window", globalThis);
  page = new FakeDocument();
  vi.stubGlobal("document", page);
  vi.spyOn(Math, "random").mockReturnValue(0.5);
  getGlucose.mockReset();
  getClockAlerts.mockReset();
  acknowledgeClockAlert.mockReset();
  snoozeClockAlert.mockReset();
  getClockFaceData.mockReset();
  getClockFaceChart.mockReset();
});

describe("PublicClockStore", () => {
  it("has no reading, age or delta before any reading arrives", async () => {
    const store = await storeOf([]);
    expect(store.currentBG).toBeNull();
    expect(store.lastUpdated).toBeNull();
    expect(store.bgDelta).toBeNull();
  });

  it("takes the range the server classified the reading in", async () => {
    const store = await storeOf([{ mgdl: 200, mills: MILLS, status: "High" }]);
    expect(store.status).toBe("High");
  });

  it("has no range before any reading arrives", async () => {
    expect((await storeOf([])).status).toBeUndefined();
  });

  it.each(["Below", "Above"])(
    "says that the reading was %s the range of the sensor",
    async (outsideSensorRange) => {
      const store = await storeOf([{ mgdl: 401, mills: MILLS, outsideSensorRange }]);
      expect(store.outsideSensorRange).toBe(outsideSensorRange);
    }
  );

  it("has no value, direction or range for a newest reading without a value", async () => {
    const store = await storeOf([
      { mgdl: 0, mills: MILLS, direction: "Flat", status: "UrgentLow" },
    ]);
    expect(store.currentBG).toBeNull();
    expect(store.direction).toBe("");
    expect(store.status).toBeUndefined();
    expect(store.lastUpdated).toBe(MILLS);
  });

  it("learns the server's clock from each answer, and keeps it through an answer without one", async () => {
    const ahead = 10 * 60_000;
    vi.useFakeTimers({ toFake: ["Date"] });
    try {
      await storeOf([{ mgdl: 120, mills: MILLS, serverMills: Date.now() + ahead }]);
      expect(serverTime(Date.now())).toBe(Date.now() + ahead);

      await storeOf([{ mgdl: 120, mills: MILLS }]);
      await storeOf([]);
      expect(serverTime(Date.now())).toBe(Date.now() + ahead);

      await storeOf([{ mgdl: 120, mills: MILLS, serverMills: Date.now() }]);
      expect(serverTime(Date.now())).toBe(Date.now());
    } finally {
      vi.useRealTimers();
    }
  });

  it("shows no change when the server serves none", async () => {
    const store = await storeOf([{ mgdl: 120, mills: MILLS }]);
    expect(store.currentBG).toBe(120);
    expect(store.lastUpdated).toBe(MILLS);
    expect(store.bgDelta).toBeNull();
  });

  it("shows the change the server serves", async () => {
    const store = await storeOf([{ mgdl: 120, mills: MILLS, delta: 4 }]);
    expect(store.bgDelta).toBe(4);
  });

  it("asks for no alerts from a face that does not show them", () => {
    const store = new PublicClockStore("clock-id");
    store.watchAlerts(false);
    store.stop();
    expect(getClockAlerts).not.toHaveBeenCalled();
    expect(store.alerts).toEqual([]);
  });

  it("keeps the last alerts when a poll fails", async () => {
    const alert = { id: "a", ruleName: "Low", severity: "critical" };
    getClockAlerts.mockResolvedValueOnce([alert]).mockRejectedValueOnce(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();
    const store = new PublicClockStore("clock-id");

    store.watchAlerts(true);
    await vi.waitFor(() => expect(store.alerts).toEqual([alert]));
    await vi.advanceTimersByTimeAsync(10_000);

    expect(getClockAlerts).toHaveBeenCalledTimes(2);
    expect(store.alerts).toEqual([alert]);
    store.stop();
    vi.useRealTimers();
  });

  it("reads no values and no chart for a face with neither", () => {
    const store = new PublicClockStore("clock-id");
    store.watchFace({ rows: [{ elements: [{ type: "sg" }, { type: "time" }] }] });
    store.stop();

    expect(getClockFaceData).not.toHaveBeenCalled();
    expect(getClockFaceChart).not.toHaveBeenCalled();
    expect(store.data).toBeNull();
    expect(store.chart).toBeNull();
  });

  it("reads the face's values and chart by its id", async () => {
    getClockFaceData.mockResolvedValue({ iob: 1.5, trackers: [] });
    getClockFaceChart.mockResolvedValue({
      chart: { glucoseData: [{ time: MILLS, sgv: 120 }] },
      predictions: null,
    });
    const store = new PublicClockStore("clock-id");

    store.watchFace({ rows: [{ elements: [{ type: "iob" }, { type: "chart" }] }] });
    await vi.waitFor(() => expect(store.chart).not.toBeNull());
    store.stop();

    expect(getClockFaceData).toHaveBeenCalledWith("clock-id");
    expect(getClockFaceChart).toHaveBeenCalledWith("clock-id");
    expect(store.data).toEqual({ iob: 1.5, trackers: [] });
    expect(store.chart?.glucoseData.map((p) => p.sgv)).toEqual([120]);
    expect(store.predictions).toBeNull();
  });

  it("keeps the last values when a poll fails", async () => {
    getClockFaceData
      .mockResolvedValueOnce({ cob: 12, trackers: [] })
      .mockRejectedValueOnce(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();
    const store = new PublicClockStore("clock-id");

    store.watchFace({ rows: [{ elements: [{ type: "cob" }] }] });
    await vi.waitFor(() => expect(store.data).toEqual({ cob: 12, trackers: [] }));
    await vi.advanceTimersByTimeAsync(60_000);

    expect(getClockFaceData).toHaveBeenCalledTimes(2);
    expect(store.data).toEqual({ cob: 12, trackers: [] });
    store.stop();
    vi.useRealTimers();
  });

  it("drops the values once the polls have failed for three intervals", async () => {
    getClockFaceData
      .mockResolvedValueOnce({ iob: 2.3, trackers: [] })
      .mockRejectedValue(new Error("offline"));
    getClockFaceChart
      .mockResolvedValueOnce({
        chart: { glucoseData: [{ time: MILLS, sgv: 120 }] },
        predictions: null,
      })
      .mockRejectedValue(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();
    const store = new PublicClockStore("clock-id");

    store.watchFace({ rows: [{ elements: [{ type: "iob" }, { type: "chart" }] }] });
    await vi.waitFor(() => expect(store.chart).not.toBeNull());
    await vi.advanceTimersByTimeAsync(2 * 60_000);
    expect(store.data).toEqual({ iob: 2.3, trackers: [] });

    await vi.advanceTimersByTimeAsync(60_000);
    expect(store.data).toBeNull();
    expect(store.chart).not.toBeNull();

    await vi.advanceTimersByTimeAsync(12 * 60_000);
    expect(store.chart).toBeNull();
    store.stop();
    vi.useRealTimers();
  });

  const chartAnswer = {
    chart: { glucoseData: [{ time: MILLS, sgv: 120 }] },
    predictions: { timestamp: "2026-12-31T14:05:00Z", predictions: { default: [120, 118] } },
  };

  it("drops the forecast with the chart on the third failed chart read in a row", async () => {
    getClockFaceChart.mockResolvedValueOnce(chartAnswer).mockRejectedValue(new Error("offline"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();
    const store = new PublicClockStore("clock-id");
    try {
      store.watchFace({ rows: [{ elements: [{ type: "chart" }] }] });
      await vi.advanceTimersByTimeAsync(10 * 60_000);
      expect(store.chart).not.toBeNull();
      expect(store.predictions).not.toBeNull();

      await vi.advanceTimersByTimeAsync(5 * 60_000);
      expect(store.chart).toBeNull();
      expect(store.predictions).toBeNull();
    } finally {
      store.stop();
      vi.useRealTimers();
    }
  });

  it("keeps values and chart through failed reads that are not three in a row", async () => {
    const offline = new Error("offline");
    for (const [read, answer] of [
      [getClockFaceData, { iob: 2.3, trackers: [] }],
      [getClockFaceChart, chartAnswer],
    ] as const) {
      read
        .mockResolvedValueOnce(answer)
        .mockRejectedValueOnce(offline)
        .mockRejectedValueOnce(offline)
        .mockResolvedValueOnce(answer)
        .mockRejectedValue(offline);
    }
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();
    const store = new PublicClockStore("clock-id");
    try {
      store.watchFace({ rows: [{ elements: [{ type: "iob" }] }] });
      await vi.advanceTimersByTimeAsync(5 * 60_000);
      expect(getClockFaceData).toHaveBeenCalledTimes(6);
      expect(store.data).toEqual({ iob: 2.3, trackers: [] });

      store.watchFace({ rows: [{ elements: [{ type: "chart" }] }] });
      await vi.advanceTimersByTimeAsync(25 * 60_000);
      expect(getClockFaceChart).toHaveBeenCalledTimes(6);
      expect(store.chart?.glucoseData.map((p) => p.sgv)).toEqual([120]);
    } finally {
      store.stop();
      vi.useRealTimers();
    }
  });

  it("names a failed chart read, and clears it when the next read succeeds", async () => {
    const answer = { chart: { glucoseData: [{ time: MILLS, sgv: 120 }] }, predictions: null };
    getClockFaceChart.mockRejectedValueOnce(new Error("offline")).mockResolvedValue(answer);
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();
    const store = new PublicClockStore("clock-id");

    store.watchFace({ rows: [{ elements: [{ type: "chart" }] }] });
    await vi.waitFor(() => expect(store.chartError).toBe("The chart data could not be loaded."));
    expect(store.chart).toBeNull();

    await vi.advanceTimersByTimeAsync(5 * 60_000);
    expect(store.chartError).toBeNull();
    expect(store.chart).not.toBeNull();
    store.stop();
    vi.useRealTimers();
  });

  it("gives a public clock no text a server wrote for a failed chart read", async () => {
    const { ApiException } = await import("@nocturne/api-client");
    getClockFaceChart.mockRejectedValue(
      new ApiException(
        "System.InvalidOperationException: connection string host=db.internal",
        500,
        "System.InvalidOperationException: connection string host=db.internal",
        {},
        null
      )
    );
    vi.spyOn(console, "error").mockImplementation(() => {});
    const store = new PublicClockStore("clock-id");

    store.watchFace({ rows: [{ elements: [{ type: "chart" }] }] });

    await vi.waitFor(() => expect(store.chartError).toBe("The chart data could not be loaded."));
    store.stop();
  });

  it.each([404, 429])("gives a %s on a public clock the fixed sentence", async (status) => {
    const { ApiException } = await import("@nocturne/api-client");
    getClockFaceChart.mockRejectedValue(new ApiException("refused", status, "", {}, null));
    vi.spyOn(console, "error").mockImplementation(() => {});
    const store = new PublicClockStore("clock-id");

    store.watchFace({ rows: [{ elements: [{ type: "chart" }] }] });

    await vi.waitFor(() => expect(store.chartError).toBe("The chart data could not be loaded."));
    store.stop();
  });

  it("tells the glucose poll whether the page is showing", async () => {
    getGlucose.mockResolvedValue([]);
    page.visibilityState = "hidden";

    await storeOf([]);

    expect(getGlucose).toHaveBeenCalledWith("clock-id", false);
  });

  it("polls at once when the page is shown or hidden", async () => {
    getGlucose.mockResolvedValue([]);
    const store = new PublicClockStore("clock-id");
    await store.start();
    expect(getGlucose).toHaveBeenLastCalledWith("clock-id", true);

    page.show("hidden");
    await vi.waitFor(() => expect(getGlucose).toHaveBeenCalledTimes(2));
    expect(getGlucose).toHaveBeenLastCalledWith("clock-id", false);

    page.show("visible");
    await vi.waitFor(() => expect(getGlucose).toHaveBeenCalledTimes(3));
    expect(getGlucose).toHaveBeenLastCalledWith("clock-id", true);

    store.stop();
    page.show("hidden");
    expect(getGlucose).toHaveBeenCalledTimes(3);
  });
  it("acknowledges and snoozes through the face, then shows its answer", async () => {
    acknowledgeClockAlert.mockResolvedValue(undefined);
    snoozeClockAlert.mockResolvedValue(undefined);
    getClockAlerts.mockResolvedValue([{ id: "e", acknowledged: true }]);
    const store = new PublicClockStore("clock-id");

    expect(await store.snooze("e", 15)).toBe(true);
    expect(await store.acknowledge("e")).toBe(true);

    expect(snoozeClockAlert).toHaveBeenCalledWith("clock-id", "e", { minutes: 15 });
    expect(acknowledgeClockAlert).toHaveBeenCalledWith("clock-id", "e");
    expect(store.alerts).toEqual([{ id: "e", acknowledged: true }]);
  });

  it("reports an action the face refused, and still shows its answer", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    acknowledgeClockAlert.mockRejectedValue(new Error("404"));
    getClockAlerts.mockResolvedValue([]);
    const store = new PublicClockStore("clock-id");

    expect(await store.acknowledge("e")).toBe(false);
    expect(getClockAlerts).toHaveBeenCalled();
  });
});

describe("PublicClockStore when its face cannot be found", () => {
  /** The API's own answer that no face has the id. */
  const faceNotFound = () =>
    new Response(
      JSON.stringify({
        type: "https://tools.ietf.org/html/rfc9110#section-15.5.5",
        title: "Not Found",
        status: 404,
        detail: "No clock face has this id.",
        code: FACE_NOT_FOUND_CODE,
        traceId: "00-trace",
      }),
      { status: 404, headers: { "content-type": "application/problem+json" } }
    );
  /** A 404 from a proxy or from tenant resolution, which names no face. */
  const bareNotFound = () => new Response("", { status: 404 });
  /** A proxy's own 404 page. */
  const htmlNotFound = () =>
    new Response("<html><body>404 page not found</body></html>", {
      status: 404,
      headers: { "content-type": "text/html" },
    });

  /** Each read throws what the generated client throws for `answer`. */
  function serve(answer: () => Response) {
    const http = { fetch: async () => answer() };
    getGlucose.mockImplementation((id: string, visible?: boolean) =>
      new ClockFacesClient("", http).getGlucose(id, visible)
    );
    getClockAlerts.mockImplementation((id: string) =>
      new ClockFaceAlertsClient("", http).getClockAlerts(id)
    );
  }

  async function sounding() {
    getGlucose.mockResolvedValueOnce([{ mgdl: 120, mills: MILLS }]);
    getClockAlerts.mockResolvedValue([{ id: "a", sounding: true }]);
    const store = new PublicClockStore("clock-id");
    await store.start();
    store.watchAlerts(true);
    await vi.advanceTimersByTimeAsync(0);
    expect(store.currentBG).toBe(120);
    expect(store.alerts).toHaveLength(1);
    return store;
  }

  it.each([
    ["an empty 404", bareNotFound],
    ["a 404 page", htmlNotFound],
  ])("keeps its alarm through %s that lasts", async (_, answer) => {
    vi.useFakeTimers();
    const store = await sounding();
    try {
      serve(answer);
      await vi.advanceTimersByTimeAsync(5 * 60_000);

      expect(store.missing).toBe(false);
      expect(store.currentBG).toBe(120);
      expect(store.alerts).toHaveLength(1);
    } finally {
      store.stop();
      vi.useRealTimers();
    }
  });

  it("keeps its alarm through the API's not-found answers for less than a minute", async () => {
    vi.useFakeTimers();
    const store = await sounding();
    try {
      serve(faceNotFound);
      await vi.advanceTimersByTimeAsync(MISSING_AFTER_MS - 10_000);

      expect(store.missing).toBe(false);
      expect(store.alerts).toHaveLength(1);
    } finally {
      store.stop();
      vi.useRealTimers();
    }
  });

  it("starts the minute again after a read of the face succeeds", async () => {
    vi.useFakeTimers();
    const store = await sounding();
    try {
      getClockAlerts.mockImplementation((id: string) =>
        new ClockFaceAlertsClient("", { fetch: async () => faceNotFound() }).getClockAlerts(id)
      );
      await vi.advanceTimersByTimeAsync(40_000);
      getClockAlerts.mockResolvedValueOnce([{ id: "a", sounding: true }]);
      await vi.advanceTimersByTimeAsync(10_000);
      await vi.advanceTimersByTimeAsync(40_000);

      expect(store.missing).toBe(false);
      expect(store.alerts).toHaveLength(1);
    } finally {
      store.stop();
      vi.useRealTimers();
    }
  });

  it("drops what it showed once the API says for a minute that the face does not exist", async () => {
    vi.useFakeTimers();
    const store = await sounding();
    try {
      serve(faceNotFound);
      await vi.advanceTimersByTimeAsync(MISSING_AFTER_MS + 10_000);

      expect(store.missing).toBe(true);
      expect(store.currentBG).toBeNull();
      expect(store.alerts).toEqual([]);

      const alertPolls = getClockAlerts.mock.calls.length;
      const glucosePolls = getGlucose.mock.calls.length;
      await vi.advanceTimersByTimeAsync(2 * MISSING_POLL_INTERVAL_MS);
      expect(getClockAlerts.mock.calls.length).toBe(alertPolls);
      expect(getGlucose.mock.calls.length).toBe(glucosePolls + 2);
    } finally {
      store.stop();
      vi.useRealTimers();
    }
  });

  it("shows the face again, with its alarms, once the face answers", async () => {
    vi.useFakeTimers();
    const store = await sounding();
    try {
      serve(faceNotFound);
      await vi.advanceTimersByTimeAsync(MISSING_AFTER_MS + 10_000);
      expect(store.missing).toBe(true);

      getGlucose.mockReset();
      getClockAlerts.mockReset();
      getGlucose.mockResolvedValue([{ mgdl: 130, mills: MILLS }]);
      getClockAlerts.mockResolvedValue([{ id: "b", sounding: true }]);
      await vi.advanceTimersByTimeAsync(MISSING_POLL_INTERVAL_MS);

      expect(store.missing).toBe(false);
      expect(store.currentBG).toBe(130);
      expect(store.alerts).toEqual([{ id: "b", sounding: true }]);
      const alertPolls = getClockAlerts.mock.calls.length;
      await vi.advanceTimersByTimeAsync(10_000);
      expect(getClockAlerts.mock.calls.length).toBeGreaterThan(alertPolls);
    } finally {
      store.stop();
      vi.useRealTimers();
    }
  });

  it("reads the values and the chart again, and goes on, once the face answers", async () => {
    vi.useFakeTimers();
    getClockFaceData.mockResolvedValueOnce({ iob: 2.3, trackers: [] });
    getClockFaceChart.mockResolvedValue({
      chart: { glucoseData: [{ time: MILLS, sgv: 120 }] },
      predictions: null,
    });
    const store = await sounding();
    try {
      store.watchFace({ rows: [{ elements: [{ type: "iob" }, { type: "chart" }] }] });
      await vi.advanceTimersByTimeAsync(0);
      expect(store.data).toEqual({ iob: 2.3, trackers: [] });

      serve(faceNotFound);
      getClockFaceData.mockImplementation((id: string) =>
        new ClockFaceDataClient("", { fetch: async () => faceNotFound() }).getClockFaceData(id)
      );
      await vi.advanceTimersByTimeAsync(MISSING_AFTER_MS + 10_000);
      expect(store.missing).toBe(true);
      expect(store.data).toBeNull();
      expect(store.chart).toBeNull();

      getGlucose.mockReset().mockResolvedValue([{ mgdl: 130, mills: MILLS }]);
      getClockAlerts.mockReset().mockResolvedValue([]);
      getClockFaceData.mockReset().mockResolvedValue({ iob: 1.1, trackers: [] });
      await vi.advanceTimersByTimeAsync(MISSING_POLL_INTERVAL_MS);
      expect(store.data).toEqual({ iob: 1.1, trackers: [] });
      expect(store.chart?.glucoseData.map((p) => p.sgv)).toEqual([120]);

      getClockFaceData.mockResolvedValue({ iob: 0.9, trackers: [] });
      getClockFaceChart.mockResolvedValue({
        chart: { glucoseData: [{ time: MILLS, sgv: 125 }] },
        predictions: null,
      });
      await vi.advanceTimersByTimeAsync(5 * 60_000);
      expect(store.data).toEqual({ iob: 0.9, trackers: [] });
      expect(store.chart?.glucoseData.map((p) => p.sgv)).toEqual([125]);
    } finally {
      store.stop();
      vi.useRealTimers();
    }
  });

  it("keeps the last answers through a failure that is not a 404", async () => {
    getGlucose.mockResolvedValueOnce([{ mgdl: 120, mills: MILLS }]);
    const store = new PublicClockStore("clock-id");
    await store.start();
    store.stop();
    getGlucose.mockRejectedValue(Object.assign(new Error("Bad Gateway"), { status: 502 }));
    getClockAlerts.mockRejectedValue(Object.assign(new Error("Bad Gateway"), { status: 502 }));

    await store.start();
    store.watchAlerts(true);
    store.stop();

    expect(store.missing).toBe(false);
    expect(store.currentBG).toBe(120);
  });
});

describe("isFaceNotFound", () => {
  const thrown = async (response: Response) => {
    try {
      await new ClockFacesClient("", { fetch: async () => response }).getGlucose("clock-id");
    } catch (err) {
      return err;
    }
    throw new Error("the client did not throw");
  };
  const coded = (status: number) =>
    new Response(JSON.stringify({ title: "Not Found", status, code: FACE_NOT_FOUND_CODE }), {
      status,
      headers: { "content-type": "application/problem+json" },
    });

  it("reads the code from the body the client parsed for the declared 404", async () => {
    expect(isFaceNotFound(await thrown(coded(404)))).toBe(true);
  });

  it("reads the code a remote query carries in its HttpError", () => {
    expect(
      isFaceNotFound({ status: 404, body: { message: "Not found", code: FACE_NOT_FOUND_CODE } })
    ).toBe(true);
  });

  it("reads the code from a body the client left as text", () => {
    const apiException = Object.assign(new Error("A server side error occurred."), {
      status: 404,
      response: JSON.stringify({ status: 404, code: FACE_NOT_FOUND_CODE }),
    });
    expect(isFaceNotFound(apiException)).toBe(true);
  });

  it("does not read a 404 with no body, a 404 page or another status as the face gone", async () => {
    expect(isFaceNotFound(await thrown(new Response("", { status: 404 })))).toBe(false);
    expect(
      isFaceNotFound(
        await thrown(
          new Response("<html>404</html>", {
            status: 404,
            headers: { "content-type": "text/html" },
          })
        )
      )
    ).toBe(false);
    expect(isFaceNotFound(await thrown(new Response("", { status: 502 })))).toBe(false);
    expect(isFaceNotFound({ status: 409, body: { code: FACE_NOT_FOUND_CODE } })).toBe(false);
  });
});
