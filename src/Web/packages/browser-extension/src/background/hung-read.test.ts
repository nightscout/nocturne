import { afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import type { RealtimeHandlers } from "./realtime";

const mocks = vi.hoisted(() => ({
  captured: { handlers: null as RealtimeHandlers | null },
  reconcile: vi.fn(async (_active: unknown[], _link: unknown) => {}),
}));

vi.mock("../lib/session", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../lib/session")>()),
  NotLinkedError: class NotLinkedError extends Error {},
  accessToken: async () => ({ server: "https://site.test", token: "token" }),
  onLinkChanged: () => () => {},
  readLink: async () => ({ server: "https://site.test", needsRelink: false }),
  sameConnection: () => true,
}));
vi.mock("../lib/settings", () => ({
  displayFrom: () => ({}),
  onSettingsChanged: () => () => {},
  readDisplay: async () => ({}),
  readSettings: async () => ({}),
  writeDisplay: async () => {},
}));
vi.mock("../lib/messages", () => ({ REFRESH_MESSAGE: "refresh" }));
vi.mock("../lib/target", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../lib/target")>()),
  NOTIFICATION_FEATURES: { buttons: false, stayOnScreen: false },
}));
vi.mock("./notifier", () => ({
  reconcile: mocks.reconcile,
  withdraw: async () => {},
  forget: async () => {},
  clearAll: async () => {},
  pressButton: async () => {},
  open: async () => {},
}));
vi.mock("./realtime", () => ({
  ensureRealtime: async (_server: string, handlers: RealtimeHandlers) => {
    mocks.captured.handlers = handlers;
  },
  stopRealtime: async () => {},
}));
vi.mock("./toolbar", () => ({ showNoReading: async () => {}, showReading: async () => {} }));

const listener = { addListener: vi.fn() };

beforeAll(() => {
  vi.stubGlobal("chrome", {
    runtime: {
      onInstalled: listener,
      onStartup: listener,
      onMessage: listener,
      openOptionsPage: vi.fn(),
    },
    alarms: { get: async () => ({}), create: async () => {}, onAlarm: listener },
    notifications: { onClicked: listener, onButtonClicked: listener },
  });
});

afterEach(() => {
  vi.restoreAllMocks();
});

describe("a background read that never answers", () => {
  it("is aborted at the deadline, and the next push reads the list again", async () => {
    const deadlines: AbortController[] = [];
    vi.spyOn(AbortSignal, "timeout").mockImplementation(() => {
      const deadline = new AbortController();
      deadlines.push(deadline);
      return deadline.signal;
    });
    const listReads = vi.fn();
    vi.stubGlobal(
      "fetch",
      vi.fn((url: RequestInfo, init?: RequestInit) => {
        const path = String(url);
        if (!path.endsWith("/api/v4/notifications")) {
          return Promise.resolve(Response.json({ preferences: {}, current: null }));
        }
        listReads();
        if (listReads.mock.calls.length > 1) return Promise.resolve(Response.json([]));
        return new Promise<Response>((_resolve, reject) =>
          init?.signal?.addEventListener("abort", () => reject(init.signal?.reason))
        );
      })
    );

    await import("./index");
    await vi.waitFor(() => expect(listReads).toHaveBeenCalledTimes(1));
    const hung = deadlines.length;

    mocks.captured.handlers!.reconnected();
    await new Promise((resolve) => setTimeout(resolve, 10));
    expect(listReads).toHaveBeenCalledTimes(1);

    for (const deadline of deadlines.slice(0, hung)) deadline.abort(new Error("deadline"));

    await vi.waitFor(() => expect(listReads).toHaveBeenCalledTimes(2));
    await vi.waitFor(() => expect(mocks.reconcile).toHaveBeenCalledTimes(1));
  });
});
