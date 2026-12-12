import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const sweepExpiredState = vi.fn();
const purgeThreadHistory = vi.fn();
vi.mock("@nocturne/bot/state-sweep", () => ({ sweepExpiredState }));
vi.mock("@nocturne/bot/thread-history", () => ({ purgeThreadHistory }));

const { startBotStateUpkeep, BOT_STATE_SWEEP_INTERVAL_MS } = await import("./state-upkeep");

const URL = "postgres://nocturne_web@db/nocturne";

describe("startBotStateUpkeep", () => {
  let stop: () => void = () => {};

  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubEnv("NOCTURNE_POSTGRES_URI", URL);
    purgeThreadHistory.mockResolvedValue(undefined);
    sweepExpiredState.mockResolvedValue(undefined);
  });

  afterEach(() => {
    stop();
    vi.useRealTimers();
    vi.unstubAllEnvs();
    vi.restoreAllMocks();
    purgeThreadHistory.mockReset();
    sweepExpiredState.mockReset();
  });

  it("deletes the kept thread history, then sweeps the bot's state database, at start", async () => {
    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(0);

    expect(purgeThreadHistory).toHaveBeenCalledExactlyOnceWith(URL);
    expect(sweepExpiredState).toHaveBeenCalledExactlyOnceWith(URL);
    expect(purgeThreadHistory.mock.invocationCallOrder[0]).toBeLessThan(
      sweepExpiredState.mock.invocationCallOrder[0]
    );
  });

  it("sweeps again on every interval", async () => {
    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(0);
    sweepExpiredState.mockClear();

    await vi.advanceTimersByTimeAsync(BOT_STATE_SWEEP_INTERVAL_MS - 1);
    expect(sweepExpiredState).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(sweepExpiredState).toHaveBeenCalledOnce();
    await vi.advanceTimersByTimeAsync(BOT_STATE_SWEEP_INTERVAL_MS);
    expect(sweepExpiredState).toHaveBeenCalledTimes(2);
  });

  it("logs a failed sweep and runs the next one on schedule", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    sweepExpiredState.mockRejectedValueOnce(new Error("connection refused"));

    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(0);

    expect(warn).toHaveBeenCalledOnce();
    await vi.advanceTimersByTimeAsync(BOT_STATE_SWEEP_INTERVAL_MS);
    expect(sweepExpiredState).toHaveBeenCalledTimes(2);
  });

  it("sweeps after a failed thread history delete, and logs it", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    purgeThreadHistory.mockRejectedValue(new Error("connection refused"));

    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(0);

    expect(warn).toHaveBeenCalledOnce();
    expect(sweepExpiredState).toHaveBeenCalledOnce();
  });

  it("does not start a sweep at an interval tick while the first one, which started after a slow thread history delete, is still running", async () => {
    purgeThreadHistory.mockReturnValue(new Promise((resolve) => setTimeout(resolve, 60_000)));
    sweepExpiredState.mockReturnValueOnce(new Promise(() => {}));

    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(BOT_STATE_SWEEP_INTERVAL_MS);

    expect(sweepExpiredState).toHaveBeenCalledOnce();
  });

  it("opens no second upkeep connection at a tick while the start-up thread history delete is still running", async () => {
    purgeThreadHistory.mockReturnValueOnce(new Promise(() => {}));

    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(3 * BOT_STATE_SWEEP_INTERVAL_MS);

    expect(purgeThreadHistory).toHaveBeenCalledOnce();
    expect(sweepExpiredState).not.toHaveBeenCalled();
  });

  it("sweeps at the first tick after a sweep that ran past its tick has ended, without another thread history delete", async () => {
    let end: () => void = () => {};
    sweepExpiredState.mockReturnValueOnce(new Promise<void>((resolve) => (end = resolve)));

    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(BOT_STATE_SWEEP_INTERVAL_MS);
    expect(sweepExpiredState).toHaveBeenCalledOnce();

    end();
    await vi.advanceTimersByTimeAsync(BOT_STATE_SWEEP_INTERVAL_MS);

    expect(sweepExpiredState).toHaveBeenCalledTimes(2);
    expect(purgeThreadHistory).toHaveBeenCalledOnce();
  });

  it("holds at most one upkeep connection at a time, whatever the steps' durations", async () => {
    let open = 0;
    let mostOpen = 0;
    const connection = (ms: number) => async () => {
      mostOpen = Math.max(mostOpen, ++open);
      await new Promise((resolve) => setTimeout(resolve, ms));
      open--;
    };
    purgeThreadHistory.mockImplementation(connection(BOT_STATE_SWEEP_INTERVAL_MS + 1));
    sweepExpiredState.mockImplementation(connection(BOT_STATE_SWEEP_INTERVAL_MS + 1));

    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(5 * BOT_STATE_SWEEP_INTERVAL_MS);

    expect(sweepExpiredState.mock.calls.length).toBeGreaterThan(1);
    expect(mostOpen).toBe(1);
  });

  it("stops sweeping when asked", async () => {
    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(0);
    sweepExpiredState.mockClear();

    stop();
    await vi.advanceTimersByTimeAsync(2 * BOT_STATE_SWEEP_INTERVAL_MS);

    expect(sweepExpiredState).not.toHaveBeenCalled();
    expect(vi.getTimerCount()).toBe(0);
  });

  it("holds no interval that keeps the process open", () => {
    const unref = vi.fn();
    vi.spyOn(globalThis, "setInterval").mockReturnValue({ unref } as never);

    stop = startBotStateUpkeep();

    expect(unref).toHaveBeenCalledOnce();
  });

  it("does nothing when no state database is configured", async () => {
    vi.stubEnv("NOCTURNE_POSTGRES_URI", undefined);
    vi.stubEnv("DATABASE_URL", undefined);

    stop = startBotStateUpkeep();
    await vi.advanceTimersByTimeAsync(2 * BOT_STATE_SWEEP_INTERVAL_MS);

    expect(sweepExpiredState).not.toHaveBeenCalled();
    expect(purgeThreadHistory).not.toHaveBeenCalled();
    expect(vi.getTimerCount()).toBe(0);
  });
});
