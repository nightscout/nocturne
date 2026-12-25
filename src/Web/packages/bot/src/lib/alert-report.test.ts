import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { REPORT_RETRY_DELAYS_MS, REPORT_TRY_BOUND_MS, reportOutcome } from "./alert-report.js";

/**
 * `RelayDeliveryWatch.Bound`: an urgent or low alert through the relay goes out on its fallback by
 * then.
 */
const RELAY_BOUND_MS = 60_000;

/** `ChatBotProvider.ReportBound`: a chat delivery with no report by then is recorded failed. */
const REPORT_BOUND_MS = 5 * 60_000;

describe("reportOutcome", () => {
  beforeEach(() => void vi.useFakeTimers());
  afterEach(() => void vi.useRealTimers());

  it("tries again until the API takes the report, inside the time the API waits for one", async () => {
    const from = Date.now();
    const report = vi.fn().mockRejectedValue(new Error("API restarting"));
    const settled = reportOutcome(report).then(
      () => "reported",
      (e: Error) => e.message
    );
    for (const delay of REPORT_RETRY_DELAYS_MS.slice(0, -1))
      await vi.advanceTimersByTimeAsync(delay);
    report.mockResolvedValue(undefined);
    await vi.runAllTimersAsync();

    await expect(settled).resolves.toBe("reported");
    expect(report).toHaveBeenCalledTimes(REPORT_RETRY_DELAYS_MS.length + 1);
    expect(Date.now() - from).toBeLessThan(REPORT_BOUND_MS - 30_000);
  });

  it("tries every few seconds until the relay's fallback is near", () => {
    let at = 0;
    const tries = [0, ...REPORT_RETRY_DELAYS_MS.map((delay) => (at += delay))].filter(
      (t) => t < RELAY_BOUND_MS
    );

    expect(tries.at(-1)).toBeGreaterThanOrEqual(45_000);
    expect(tries.at(-1)).toBeLessThanOrEqual(50_000);
    expect(Math.max(...tries.slice(1).map((t, i) => t - tries[i]!))).toBeLessThanOrEqual(8_000);
  });

  it("goes on to the next try when one hangs", async () => {
    const report = vi.fn().mockReturnValueOnce(new Promise(() => {}));
    report.mockResolvedValue(undefined);
    const settled = reportOutcome(report);
    await vi.advanceTimersByTimeAsync(REPORT_TRY_BOUND_MS + REPORT_RETRY_DELAYS_MS[0]!);
    await settled;

    expect(report).toHaveBeenCalledTimes(2);
  });

  it("gives up with the last error", async () => {
    const report = vi.fn().mockRejectedValue(new Error("API down"));
    const settled = reportOutcome(report).catch((e: Error) => e.message);
    await vi.runAllTimersAsync();

    await expect(settled).resolves.toBe("API down");
    expect(report).toHaveBeenCalledTimes(REPORT_RETRY_DELAYS_MS.length + 1);
  });

  it.each([400, 404, 409, 410, 422])(
    "does not repeat a report the API refused with %i",
    async (status) => {
      const report = vi.fn().mockRejectedValue(Object.assign(new Error("refused"), { status }));

      await expect(reportOutcome(report)).rejects.toThrow("refused");

      expect(report).toHaveBeenCalledOnce();
    }
  );

  it.each([401, 403, 429, 503])("repeats a report the API answered with %i", async (status) => {
    const report = vi.fn().mockRejectedValueOnce(Object.assign(new Error("later"), { status }));
    report.mockResolvedValue(undefined);
    const settled = reportOutcome(report);
    await vi.runAllTimersAsync();
    await settled;

    expect(report).toHaveBeenCalledTimes(2);
  });
});
