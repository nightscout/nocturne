import { EventEmitter } from "node:events";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { BotApiClient } from "@nocturne/bot";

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

  it("ends inside Docker's default 10 s stop grace period", async () => {
    const { EXIT_DEADLINE_MS, DRAIN_WAIT_MS } = await load();

    expect(EXIT_DEADLINE_MS).toBeLessThan(10_000);
    expect(DRAIN_WAIT_MS).toBeLessThan(EXIT_DEADLINE_MS);
  });

  it("records a delivery still in flight after the drain's wait as failed, and only then shuts telemetry down and exits", async () => {
    const {
      stopServer,
      setTelemetryShutdown,
      trackDelivery,
      STOPPED_BEFORE_CONFIRMED,
      DRAIN_WAIT_MS,
    } = await load();
    const { api, markFailed } = client();
    const order: string[] = [];
    const recorded = Promise.withResolvers<void>();
    markFailed.mockImplementation(async () => {
      order.push("record started");
      await recorded.promise;
      order.push("recorded");
    });
    setTelemetryShutdown(async () => void order.push("telemetry"));
    const exit = vi.fn(() => void order.push("exit"));
    void trackDelivery("d-1", api, () => new Promise(() => {}));

    const stopped = stopServer(exit);
    await vi.advanceTimersByTimeAsync(DRAIN_WAIT_MS - 1);
    expect(markFailed).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(markFailed).toHaveBeenCalledExactlyOnceWith("d-1", {
      error: STOPPED_BEFORE_CONFIRMED,
    });
    expect(exit).not.toHaveBeenCalled();
    recorded.resolve();
    await stopped;

    expect(order).toEqual(["record started", "recorded", "telemetry", "exit"]);
  });

  it("exits at once, with telemetry shut down, when nothing is in flight", async () => {
    const { stopServer, setTelemetryShutdown } = await load();
    const telemetry = vi.fn().mockResolvedValue(undefined);
    setTelemetryShutdown(telemetry);
    const exit = vi.fn();

    await stopServer(exit);

    expect(telemetry).toHaveBeenCalledOnce();
    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });

  it("exits without telemetry or a server close when none was set", async () => {
    const { stopServer } = await load();
    const exit = vi.fn();

    await stopServer(exit);

    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });

  it("holds the exit for the server close, even with nothing in flight, until it finishes", async () => {
    const { stopServer, setServerClose, setTelemetryShutdown } = await load();
    const closed = Promise.withResolvers<void>();
    const close = vi.fn(() => closed.promise);
    const telemetry = vi.fn().mockResolvedValue(undefined);
    setServerClose(close);
    setTelemetryShutdown(telemetry);
    const exit = vi.fn();

    const stopped = stopServer(exit);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(close).toHaveBeenCalledOnce();
    expect(exit).not.toHaveBeenCalled();
    expect(telemetry).not.toHaveBeenCalled();
    closed.resolve();
    await stopped;

    expect(telemetry).toHaveBeenCalledOnce();
    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });

  it("closes the server beside the drain, not after it", async () => {
    const { stopServer, setServerClose, trackDelivery } = await load();
    const { api } = client();
    const close = vi.fn().mockResolvedValue(undefined);
    setServerClose(close);
    void trackDelivery("d-1", api, () => new Promise(() => {}));

    void stopServer(vi.fn());
    await vi.advanceTimersByTimeAsync(0);

    expect(close).toHaveBeenCalledOnce();
  });

  it("still records the deliveries when the server close fails", async () => {
    const { stopServer, setServerClose, trackDelivery, DRAIN_WAIT_MS } =
      await load();
    const { api, markFailed } = client();
    setServerClose(async () => {
      throw new Error("bridge would not disconnect");
    });
    const exit = vi.fn();
    void trackDelivery("d-1", api, () => new Promise(() => {}));

    const stopped = stopServer(exit);
    await vi.advanceTimersByTimeAsync(DRAIN_WAIT_MS);
    await stopped;

    expect(markFailed).toHaveBeenCalledOnce();
    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });

  it.each(["SIGTERM", "SIGINT"])("runs on %s alone", async (signal) => {
    const { registerStopSignals } = await load();
    const exit = vi.fn();
    const signals = new EventEmitter();
    registerStopSignals(signals, exit);

    signals.emit(signal);
    await vi.advanceTimersByTimeAsync(0);

    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });

  it("runs once however many signals arrive", async () => {
    const {
      registerStopSignals,
      setTelemetryShutdown,
      setServerClose,
      trackDelivery,
      DRAIN_WAIT_MS,
    } = await load();
    const { api, markFailed } = client();
    const telemetry = vi.fn().mockResolvedValue(undefined);
    const close = vi.fn().mockResolvedValue(undefined);
    setTelemetryShutdown(telemetry);
    setServerClose(close);
    const exit = vi.fn();
    const signals = new EventEmitter();
    registerStopSignals(signals, exit);
    void trackDelivery("d-1", api, () => new Promise(() => {}));

    signals.emit("SIGTERM");
    signals.emit("SIGINT");
    signals.emit("SIGTERM");
    await vi.advanceTimersByTimeAsync(DRAIN_WAIT_MS);

    expect(markFailed).toHaveBeenCalledOnce();
    expect(close).toHaveBeenCalledOnce();
    expect(telemetry).toHaveBeenCalledOnce();
    expect(exit).toHaveBeenCalledOnce();
  });

  it("exits at the deadline, not before, when the server close never finishes", async () => {
    const { stopServer, setServerClose, EXIT_DEADLINE_MS } = await load();
    setServerClose(() => new Promise(() => {}));
    const exit = vi.fn();

    const stopped = stopServer(exit);
    await vi.advanceTimersByTimeAsync(EXIT_DEADLINE_MS - 1);
    expect(exit).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    await stopped;

    expect(exit).toHaveBeenCalledExactlyOnceWith(0);
  });

  it("exits at the deadline, not before, when telemetry never finishes shutting down", async () => {
    const { stopServer, setTelemetryShutdown, EXIT_DEADLINE_MS } = await load();
    setTelemetryShutdown(() => new Promise(() => {}));
    const exit = vi.fn();

    const stopped = stopServer(exit);
    await vi.advanceTimersByTimeAsync(EXIT_DEADLINE_MS - 1);
    expect(exit).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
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
