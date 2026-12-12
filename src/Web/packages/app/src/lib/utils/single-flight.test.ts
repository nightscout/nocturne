import { describe, expect, it } from "vitest";
import { singleFlightWithRerun } from "./single-flight";

function gate() {
  let open!: () => void;
  let fail!: (error: Error) => void;
  const promise = new Promise<void>((resolve, reject) => {
    open = resolve;
    fail = reject;
  });
  return { promise, open, fail };
}

describe("singleFlightWithRerun", () => {
  it("runs a call at once when idle", async () => {
    let runs = 0;
    const call = singleFlightWithRerun(async () => {
      runs += 1;
    });

    await call();
    expect(runs).toBe(1);
    await call();
    expect(runs).toBe(2);
  });

  it("gives any number of calls during a flight exactly one more run, after it", async () => {
    const gates = [gate(), gate()];
    const log: string[] = [];
    const call = singleFlightWithRerun(async () => {
      const index = log.filter((entry) => entry.startsWith("start")).length;
      log.push(`start${index}`);
      await gates[index].promise;
      log.push(`end${index}`);
    });

    const first = call();
    const joined = [call(), call(), call(), call()];
    expect(log).toEqual(["start0"]);

    gates[0].open();
    await first;
    await Promise.resolve();
    expect(log).toEqual(["start0", "end0", "start1"]);

    gates[1].open();
    await Promise.all(joined);
    expect(log).toEqual(["start0", "end0", "start1", "end1"]);
  });

  it("starts no run for calls after the trailing run has started", async () => {
    const gates = [gate(), gate(), gate()];
    let started = 0;
    const call = singleFlightWithRerun(async () => {
      await gates[started++].promise;
    });

    const first = call();
    const second = call();
    gates[0].open();
    await first;
    await Promise.resolve();
    expect(started).toBe(2);

    const third = call();
    expect(started).toBe(2);
    gates[1].open();
    await second;
    await Promise.resolve();
    expect(started).toBe(3);
    gates[2].open();
    await third;
  });

  it("starts a call after a finished run at once", async () => {
    let started = 0;
    const call = singleFlightWithRerun(async () => {
      started += 1;
    });

    await call();
    void call();

    expect(started).toBe(2);
  });

  it("never runs the task twice at once, including a call between a run's end and its trailing run", async () => {
    const gates = [gate(), gate(), gate()];
    let started = 0;
    let running = 0;
    let most = 0;
    const call = singleFlightWithRerun(async () => {
      const mine = gates[started++];
      running += 1;
      most = Math.max(most, running);
      await mine.promise;
      running -= 1;
    });

    const first = call();
    const trailing = call();
    gates[0].open();
    await first;
    const late = call();
    gates[1].open();
    gates[2].open();
    await Promise.all([trailing, late]);

    expect(most).toBe(1);
  });

  it("is not wedged by a run that fails", async () => {
    let runs = 0;
    const failing = gate();
    const call = singleFlightWithRerun(async () => {
      runs += 1;
      if (runs === 1) await failing.promise;
    });

    const first = call();
    const trailing = call();
    failing.fail(new Error("boom"));

    await expect(first).rejects.toThrow("boom");
    await trailing;
    expect(runs).toBe(2);

    await call();
    expect(runs).toBe(3);
  });

  it("is not wedged by a task that throws before it awaits", async () => {
    let runs = 0;
    const call = singleFlightWithRerun(() => {
      runs += 1;
      if (runs === 1) throw new Error("sync");
      return Promise.resolve();
    });

    await expect(call()).rejects.toThrow("sync");
    await call();
    expect(runs).toBe(2);
  });
});
