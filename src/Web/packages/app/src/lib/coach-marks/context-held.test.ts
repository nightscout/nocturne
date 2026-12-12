import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CoachMarkContext } from "@nocturne/coach";
import type {
  CoachMarkAdapter,
  MarkRegistration,
  MarkState,
  SequenceConfig,
} from "@nocturne/coach";
import { coachLabels } from "./copy.svelte";

const SETTLE = 10;

const sequences: SequenceConfig = {
  tour: { priority: 100, steps: ["tour.one", "tour.two"] },
  started: { priority: 1, steps: ["started.one"], startOnly: true },
};

function registration(key: string): MarkRegistration {
  return { key, step: 0, title: key, description: key, priority: 0, element: {} as HTMLElement };
}

function stored(markKey: string, status: MarkState["status"]): MarkState {
  return { id: markKey, markKey, status, seenAt: null, completedAt: null };
}

function create(fetchAll: CoachMarkAdapter["fetchAll"] = async () => []) {
  const adapter: CoachMarkAdapter = { fetchAll, update: async () => {} };
  return new CoachMarkContext(adapter, coachLabels(), sequences, SETTLE, 2000);
}

const settle = () => vi.advanceTimersByTime(SETTLE * 2);

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  vi.useRealTimers();
});

describe("a held coach context", () => {
  it("selects nothing while held, and shows the waiting mark on release", async () => {
    const context = create();
    context.setHeld(true);
    context.register(registration("tour.one"));
    await context.initialize();
    settle();

    expect(context.pending).toBe(true);
    expect(context.activeKey).toBeNull();
    expect(context.busy).toBe(false);

    context.setHeld(false);
    settle();

    expect(context.activeKey).toBe("tour.one");
    expect(context.busy).toBe(true);
  });

  it("hides a selected mark while held, without marking it seen, and shows it again on release", async () => {
    const context = create();
    context.register(registration("tour.one"));
    await context.initialize();
    settle();
    expect(context.activeKey).toBe("tour.one");

    context.setHeld(true);

    expect(context.activeKey).toBeNull();
    expect(context.busy).toBe(true);
    expect(context.getStatus("tour.one")).toBe("unseen");

    context.setHeld(false);

    expect(context.activeKey).toBe("tour.one");
  });

  it("still shows a run the reader started", async () => {
    const context = create();
    context.setHeld(true);
    context.register(registration("started.one"));
    await context.initialize();

    context.startSequence("started");

    expect(context.activeKey).toBe("started.one");
    expect(context.busy).toBe(true);
  });
});

describe("pending", () => {
  it("is false before the stored states load and once every mark on the page is done", async () => {
    const context = create(async () => [
      stored("tour.one", "completed"),
      stored("tour.two", "dismissed"),
    ]);
    context.register(registration("tour.one"));
    context.register(registration("tour.two"));
    expect(context.pending).toBe(false);

    await context.initialize();

    expect(context.pending).toBe(false);
  });

  it("is false once the tour is dismissed, until the next navigation", async () => {
    const context = create();
    context.register(registration("tour.one"));
    context.register(registration("tour.two"));
    await context.initialize();
    settle();

    context.dismiss("tour.one");

    expect(context.pending).toBe(false);
    expect(context.busy).toBe(false);
  });

  it("is false while the marks are switched off", async () => {
    const context = create();
    context.register(registration("tour.one"));
    await context.initialize();
    context.setDisabled(true);

    expect(context.pending).toBe(false);
    context.setDisabled(false);
  });
});

describe("settled", () => {
  it("turns true one settle delay after the stored states load", async () => {
    const context = create();
    await context.initialize();
    expect(context.settled).toBe(false);

    settle();

    expect(context.settled).toBe(true);
  });

  it("turns true when the stored states cannot be read, with nothing pending", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const context = create(async () => {
      throw new Error("offline");
    });
    context.register(registration("tour.one"));

    await context.initialize();

    expect(context.settled).toBe(true);
    expect(context.pending).toBe(false);
  });
});
