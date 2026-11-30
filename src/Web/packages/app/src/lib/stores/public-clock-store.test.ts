import { describe, it, expect, vi, beforeEach } from "vitest";

const getGlucose = vi.fn();
const getClockAlerts = vi.fn();
const acknowledgeClockAlert = vi.fn();
const snoozeClockAlert = vi.fn();
const getClockFaceData = vi.fn();
const getClockFaceChart = vi.fn();
vi.mock("#lib/api/browser-clients.js", () => ({
  clockFacesClient: () => ({ getGlucose }),
  clockFaceAlertsClient: () => ({ getClockAlerts, acknowledgeClockAlert, snoozeClockAlert }),
  clockFaceDataClient: () => ({ getClockFaceData, getClockFaceChart }),
}));

const { PublicClockStore, FACE_NOT_FOUND_CODE, MISSING_AFTER_MS, MISSING_POLL_INTERVAL_MS } = await import(
  "./public-clock-store.svelte"
);

const MILLS = Date.UTC(2026, 11, 31, 14, 5);

async function storeOf(readings: unknown[]) {
  getGlucose.mockResolvedValue(readings);
  const store = new PublicClockStore("clock-id");
  await store.start();
  store.stop();
  return store;
}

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

  it("claims no change from a lone reading", async () => {
    const store = await storeOf([{ mgdl: 120, mills: MILLS }]);
    expect(store.currentBG).toBe(120);
    expect(store.lastUpdated).toBe(MILLS);
    expect(store.bgDelta).toBeNull();
  });

  it("measures the change against the previous reading", async () => {
    const store = await storeOf([
      { mgdl: 120, mills: MILLS },
      { mgdl: 113, mills: MILLS - 5 * 60_000 },
    ]);
    expect(store.bgDelta).toBe(7);
  });

  it("prefers the delta the reading carried", async () => {
    const store = await storeOf([
      { mgdl: 120, mills: MILLS, delta: 4 },
      { mgdl: 113, mills: MILLS - 5 * 60_000 },
    ]);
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
      .mockResolvedValueOnce({ chart: { glucoseData: [{ time: MILLS, sgv: 120 }] }, predictions: null })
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
  /** The API's own answer that no face has the id, as NSwag throws it. */
  const faceNotFound = () =>
    Object.assign(new Error("Not Found"), {
      status: 404,
      response: JSON.stringify({ status: 404, title: "Not Found", code: FACE_NOT_FOUND_CODE }),
    });
  /** A 404 from a proxy or from tenant resolution, which names no face. */
  const bareNotFound = () => Object.assign(new Error("Not Found"), { status: 404, response: "" });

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

  it("keeps its alarm through a bare 404 that lasts", async () => {
    vi.useFakeTimers();
    const store = await sounding();
    try {
      getGlucose.mockRejectedValue(bareNotFound());
      getClockAlerts.mockRejectedValue(bareNotFound());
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
      getGlucose.mockRejectedValue(faceNotFound());
      getClockAlerts.mockRejectedValue(faceNotFound());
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
      getClockAlerts.mockRejectedValue(faceNotFound());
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
      getGlucose.mockRejectedValue(faceNotFound());
      getClockAlerts.mockRejectedValue(faceNotFound());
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
      getGlucose.mockRejectedValue(faceNotFound());
      getClockAlerts.mockRejectedValue(faceNotFound());
      await vi.advanceTimersByTimeAsync(MISSING_AFTER_MS + 10_000);
      expect(store.missing).toBe(true);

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
