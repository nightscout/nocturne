import { beforeAll, describe, expect, it, vi } from "vitest";
import type { RealtimeHandlers } from "./realtime";

const mocks = vi.hoisted(() => ({
  captured: { handlers: null as RealtimeHandlers | null },
  pushed: [] as string[],
  settingsChanged: { run: () => {} },
  serverMills: vi.fn(() => Date.now()),
  showReading: vi.fn(
    async (_summary: unknown, _display: unknown, _settings: unknown, _now: number) => {}
  ),
  getNotifications: vi.fn(async () => [] as unknown[]),
  reconcile: vi.fn(async (_active: unknown[], _link: unknown) => {}),
}));

vi.mock("../lib/api", () => ({
  nocturne: async () => ({
    notifications: { getNotifications: mocks.getNotifications },
    preferences: { getPreferences: async () => ({ preferences: {} }) },
    summary: { getSummary: async () => ({ current: null, serverMills: mocks.serverMills() }) },
  }),
}));
vi.mock("../lib/session", () => ({
  NotLinkedError: class NotLinkedError extends Error {},
  onLinkChanged: () => () => {},
  readLink: async () => ({ server: "https://site.test", needsRelink: false }),
  sameConnection: () => true,
}));
vi.mock("../lib/settings", () => ({
  displayFrom: () => ({}),
  onSettingsChanged: (run: () => void) => {
    mocks.settingsChanged.run = run;
    return () => {};
  },
  readDisplay: async () => ({}),
  readSettings: async () => ({}),
  writeDisplay: async () => {},
}));
vi.mock("../lib/messages", () => ({ REFRESH_MESSAGE: "refresh" }));
vi.mock("../lib/target", () => ({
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
vi.mock("./toolbar", () => ({ showNoReading: async () => {}, showReading: mocks.showReading }));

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

function pushed(id: string) {
  return { id } as Parameters<RealtimeHandlers["notificationCreated"]>[0];
}

describe("background notification reads", () => {
  it("reads the list twice for a push and a burst of pushes and a reconnect that land during its read", async () => {
    await import("./index");
    await vi.waitFor(() => expect(mocks.captured.handlers).not.toBeNull());
    await vi.waitFor(() => expect(mocks.reconcile).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 10));
    mocks.getNotifications.mockClear();
    mocks.reconcile.mockClear();
    let releaseFirstRead!: () => void;
    const firstReadHeld = new Promise<void>((resolve) => (releaseFirstRead = resolve));
    mocks.getNotifications.mockImplementation(async () => {
      const listed = mocks.pushed.map((id) => ({ id }));
      if (mocks.getNotifications.mock.calls.length === 1) await firstReadHeld;
      return listed;
    });

    const handlers = mocks.captured.handlers!;
    mocks.pushed.push("a");
    handlers.notificationCreated(pushed("a"));
    await vi.waitFor(() => expect(mocks.getNotifications).toHaveBeenCalledTimes(1));

    for (const id of ["b", "c", "d", "e"]) {
      mocks.pushed.push(id);
      handlers.notificationCreated(pushed(id));
    }
    handlers.reconnected();
    releaseFirstRead();
    await new Promise((resolve) => setTimeout(resolve, 10));

    expect(mocks.getNotifications).toHaveBeenCalledTimes(2);
    expect(mocks.reconcile.mock.calls.at(-1)?.[0]).toEqual(
      ["a", "b", "c", "d", "e"].map((id) => ({ id }))
    );
  });
});

describe("the toolbar's reading", () => {
  it.each([-10, 15])("is aged by the site's clock on a device %d minutes ahead", async (ahead) => {
    await import("./index");
    await vi.waitFor(() => expect(mocks.captured.handlers).not.toBeNull());
    await new Promise((resolve) => setTimeout(resolve, 10));
    mocks.showReading.mockClear();
    mocks.serverMills.mockImplementation(() => Date.now() - ahead * 60_000);

    mocks.settingsChanged.run();
    await vi.waitFor(() => expect(mocks.showReading).toHaveBeenCalled());

    const offBy = Date.now() - ahead * 60_000 - mocks.showReading.mock.calls[0][3];
    expect(Math.abs(offBy)).toBeLessThan(1_000);
  });
});
