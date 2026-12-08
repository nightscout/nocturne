import { EventEmitter } from "node:events";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { BotApiClient } from "@nocturne/bot";

const DRAIN_WAIT_MS = 5_000;

function client() {
  const markFailed = vi.fn().mockResolvedValue(undefined);
  return {
    api: { alerts: { markFailed } } as unknown as BotApiClient,
    markFailed,
  };
}

describe("the one stop of the web app", () => {
  beforeEach(() => {
    vi.resetModules();
    vi.useFakeTimers();
    vi.spyOn(console, "error").mockImplementation(() => {});
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  async function load() {
    const shutdown = await import("./shutdown");
    const deliveries = await import("./bot/in-flight-deliveries");
    return { ...shutdown, ...deliveries };
  }

  it("records a delivery still in flight after the drain's wait as failed, then shuts telemetry down, then exits", async () => {
    const {
      stopServer,
      setTelemetryShutdown,
      trackDelivery,
      STOPPED_BEFORE_CONFIRMED,
    } = await load();
    const { api, markFailed } = client();
    const order: string[] = [];
    markFailed.mockImplementation(async () => void order.push("recorded"));
    setTelemetryShutdown(async () => void order.push("telemetry"));
    const exit = vi.fn(() => void order.push("exit"));
    void trackDelivery("d-1", api, () => new Promise(() => {}));

    const stopped = stopServer(exit);
    await vi.advanceTimersByTimeAsync(DRAIN_WAIT_MS - 1);
    expect(exit).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    await stopped;

    expect(markFailed).toHaveBeenCalledExactlyOnceWith("d-1", {
      error: STOPPED_BEFORE_CONFIRMED,
    });
    expect(order).toEqual(["recorded", "telemetry", "exit"]);
  });

  it("exits at once, with telemetry shut down, when nothing is in flight, and with telemetry off", async () => {
    const { stopServer, setTelemetryShutdown } = await load();
    const telemetry = vi.fn().mockResolvedValue(undefined);
    setTelemetryShutdown(telemetry);
    const exit = vi.fn();

    await stopServer(exit);

    expect(telemetry).toHaveBeenCalledOnce();
    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });

  it("exits without telemetry when none was set", async () => {
    const { stopServer } = await load();
    const exit = vi.fn();

    await stopServer(exit);

    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });

  it("runs once however many signals arrive", async () => {
    const { registerStopSignals, setTelemetryShutdown, trackDelivery } =
      await load();
    const { api, markFailed } = client();
    const telemetry = vi.fn().mockResolvedValue(undefined);
    setTelemetryShutdown(telemetry);
    const exit = vi.fn();
    const signals = new EventEmitter();
    registerStopSignals(signals, exit);
    void trackDelivery("d-1", api, () => new Promise(() => {}));

    signals.emit("SIGTERM");
    signals.emit("SIGINT");
    signals.emit("SIGTERM");
    await vi.advanceTimersByTimeAsync(DRAIN_WAIT_MS);

    expect(markFailed).toHaveBeenCalledOnce();
    expect(telemetry).toHaveBeenCalledOnce();
    expect(exit).toHaveBeenCalledOnce();
  });

  it("still exits when telemetry never finishes shutting down, before Docker's kill at 10 s", async () => {
    const { stopServer, setTelemetryShutdown } = await load();
    setTelemetryShutdown(() => new Promise(() => {}));
    const exit = vi.fn();

    const stopped = stopServer(exit);
    await vi.advanceTimersByTimeAsync(9_999);
    await stopped;

    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });

  it("still exits when telemetry fails to shut down", async () => {
    const { stopServer, setTelemetryShutdown } = await load();
    setTelemetryShutdown(async () => {
      throw new Error("collector unreachable");
    });
    const exit = vi.fn();

    await stopServer(exit);

    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });
});
