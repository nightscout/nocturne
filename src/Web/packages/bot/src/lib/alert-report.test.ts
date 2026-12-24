import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { REPORT_RETRY_DELAYS_MS, reportOutcome } from "./alert-report.js";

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
      (e: Error) => e.message,
    );
    for (const delay of REPORT_RETRY_DELAYS_MS.slice(0, -1)) await vi.advanceTimersByTimeAsync(delay);
    report.mockResolvedValue(undefined);
    await vi.runAllTimersAsync();

    await expect(settled).resolves.toBe("reported");
    expect(report).toHaveBeenCalledTimes(REPORT_RETRY_DELAYS_MS.length + 1);
    expect(Date.now() - from).toBeLessThan(REPORT_BOUND_MS - 30_000);
  });

  it("gives up with the last error", async () => {
    const report = vi.fn().mockRejectedValue(new Error("API down"));
    const settled = reportOutcome(report).catch((e: Error) => e.message);
    await vi.runAllTimersAsync();

    await expect(settled).resolves.toBe("API down");
    expect(report).toHaveBeenCalledTimes(REPORT_RETRY_DELAYS_MS.length + 1);
  });

  it.each([400, 404, 409, 410, 422])("does not repeat a report the API refused with %i", async (status) => {
    const report = vi.fn().mockRejectedValue(Object.assign(new Error("refused"), { status }));

    await expect(reportOutcome(report)).rejects.toThrow("refused");

    expect(report).toHaveBeenCalledOnce();
  });

  it.each([401, 403, 429, 503])("repeats a report the API answered with %i", async (status) => {
    const report = vi.fn().mockRejectedValueOnce(Object.assign(new Error("later"), { status }));
    report.mockResolvedValue(undefined);
    const settled = reportOutcome(report);
    await vi.runAllTimersAsync();
    await settled;

    expect(report).toHaveBeenCalledTimes(2);
  });
});
