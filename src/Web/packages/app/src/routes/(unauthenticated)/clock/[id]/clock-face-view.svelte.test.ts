import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage, userEvent } from "vitest/browser";
import { page } from "$app/state";
import { createQueryResource, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const navigation = vi.hoisted(() => ({ goto: vi.fn(async () => {}) }));
const face = vi.hoisted(() => ({ settings: {} as Record<string, unknown> }));
const store = $state({ alerts: [] as unknown[], missing: false });
const audio = vi.hoisted(() => ({
  unlockAlarmAudio: vi.fn(async () => true),
  startAlarmSound: vi.fn((id: string | null, _options?: unknown) => ({
    done: id === "chime" ? Promise.resolve() : new Promise<void>(() => {}),
    stop: () => {},
    stopUpTo: () => {},
  })),
  watchAlarmAudio: vi.fn(() => () => {}),
}));
vi.mock("#lib/audio/alarm-sounds.js", async () => {
  const { fakeTrackedAlarms } = await import("#lib/test-stubs/tracked-alarms.js");
  const tracked = fakeTrackedAlarms((id, options) => audio.startAlarmSound(id, options));
  return { ...audio, trackAlarm: tracked.trackAlarm };
});
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  ...navigation,
}));
vi.mock("#lib/stores/public-clock-store.svelte.js", () => ({
  PublicClockStore: class {
    demoMode = false;
    get alerts() {
      return store.alerts;
    }
    get missing() {
      return store.missing;
    }
    watchAlerts() {}
    watchFace() {}
    start() {}
    stop() {}
  },
}));
vi.mock("#lib/stores/realtime-store.svelte.js", async () => {
  const { getContext, setContext } = await import("svelte");
  return {
    setClockGlucoseSource: (source: unknown) => setContext("clock-glucose", source),
    getClockGlucoseSource: () => getContext("clock-glucose"),
  };
});
vi.mock("#lib/components/clock/ClockFaceRenderer.svelte", () => ({ default: () => {} }));
const remote = vi.hoisted(() => ({ getById: vi.fn() }));
vi.mock("#lib/api/generated/clockFaces.generated.remote.js", () => remote);

const savedFace = () =>
  remoteQuery(() => ({ id: "f", config: { rows: [], settings: face.settings } }));

/** A query whose first read and each refresh after it answer the next step, the last one for good. */
function faceAnswers(...steps: Array<{ fail: unknown } | { face: unknown }>) {
  let at = 0;
  const query = createQueryResource(async () => {
    const step = steps[Math.min(at++, steps.length - 1)];
    if ("fail" in step) throw step.fail;
    return step.face;
  });
  vi.spyOn(query, "refresh");
  remote.getById.mockReturnValue(query);
  return query;
}

/** A remote query's rejection, as the client hands it over. */
const rejected = (status: number, code?: string) => ({
  status,
  body: {
    status,
    message: status === 404 ? "Not found" : "Bad Gateway",
    ...(code ? { code } : {}),
  },
});

import ClockFaceView from "./+page@.svelte";
import { words } from "#lib/test-utils/words.js";
import { AlarmUrgency } from "@nocturne/api-client";

describe("clock face view", () => {
  beforeEach(() => {
    page.params.id = "11111111-1111-1111-1111-111111111111";
    navigation.goto.mockClear();
    face.settings = {};
    remote.getById.mockReset();
    remote.getById.mockImplementation(savedFace);
    store.alerts = [];
    store.missing = false;
    page.url = new URL("http://localhost/clock/11111111-1111-1111-1111-111111111111");
    audio.startAlarmSound.mockClear();
    localStorage.removeItem("nocturne:clock-sound-on");
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  const tap = (target: Element) => {
    target.dispatchEvent(new PointerEvent("pointerdown", { pointerType: "touch", bubbles: true }));
    target.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
  };

  it("offers Edit to a caller holding sharing.manage", async () => {
    page.data.effectivePermissions = ["sharing.manage"];
    await render(ClockFaceView);
    await expect.element(browserPage.getByRole("button", { name: "Edit" })).toBeInTheDocument();
  });

  it("withholds Edit from a caller without it", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    await render(ClockFaceView);
    await expect.element(browserPage.getByRole("button", { name: "Back" })).toBeInTheDocument();
    expect(browserPage.getByRole("button", { name: "Edit" }).query()).toBeNull();
  });

  it("shows the bar on a tap and hides it, untappable, a few seconds later", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    await render(ClockFaceView);
    const nav = browserPage.getByTestId("clock-nav");
    await expect.element(nav).toHaveAttribute("data-revealed", "false");

    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      document.body.dispatchEvent(
        new PointerEvent("pointerdown", { pointerType: "touch", bubbles: true })
      );
      await expect.element(nav).toHaveAttribute("data-revealed", "true");
      expect(nav.element().hasAttribute("inert")).toBe(false);

      await vi.advanceTimersByTimeAsync(5000);
      await expect.element(nav).toHaveAttribute("data-revealed", "false");
      expect(nav.element().hasAttribute("inert")).toBe(true);
    } finally {
      vi.useRealTimers();
    }
  });

  it("takes the tap that shows the hidden bar for itself, not for the button under it", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    await render(ClockFaceView);
    const nav = browserPage.getByTestId("clock-nav");
    const back = browserPage.getByRole("button", { name: "Back" });
    await expect.element(nav).toHaveAttribute("data-revealed", "false");

    tap(back.element());
    await expect.element(nav).toHaveAttribute("data-revealed", "true");
    expect(navigation.goto).not.toHaveBeenCalled();

    tap(back.element());
    expect(navigation.goto).toHaveBeenCalledTimes(1);
  });

  it("keeps the screen on, and says so in the bar", async () => {
    const request = vi.fn(async () =>
      Object.assign(new EventTarget(), { released: false, release: async () => {} })
    );
    const original = Object.getOwnPropertyDescriptor(navigator, "wakeLock");
    Object.defineProperty(navigator, "wakeLock", { configurable: true, value: { request } });
    try {
      page.data.effectivePermissions = ["glucose.read"];
      await render(ClockFaceView);

      await expect.element(browserPage.getByText("Screen stays on")).toBeInTheDocument();
      expect(request).toHaveBeenCalledWith("screen");
    } finally {
      if (original) Object.defineProperty(navigator, "wakeLock", original);
      else Reflect.deleteProperty(navigator, "wakeLock");
    }
  });

  it("offers sound on this screen only on a face that shows alerts", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    const quiet = await render(ClockFaceView);
    await expect.element(browserPage.getByRole("button", { name: "Back" })).toBeInTheDocument();
    expect(browserPage.getByRole("button", { name: /Sound on this screen/ }).query()).toBeNull();
    quiet.unmount();

    face.settings = { showAlerts: true };
    await render(ClockFaceView);
    await expect
      .element(browserPage.getByRole("button", { name: /Sound on this screen/ }))
      .toBeInTheDocument();
  });

  it("plays the sound for an alarm the API says sounds, once a person turns it on", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    face.settings = { showAlerts: true };
    store.alerts = [{ id: "a", ruleName: "Low", sounding: true, sound: "urgent" }];
    await render(ClockFaceView);

    await browserPage.getByRole("button", { name: /Sound on this screen/ }).click();

    await vi.waitFor(() =>
      expect(audio.startAlarmSound).toHaveBeenCalledWith(
        null,
        expect.objectContaining({ urgency: AlarmUrgency.Urgent })
      )
    );
  });

  it("stops the sound when the last alarm clears", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    face.settings = { showAlerts: true };
    store.alerts = [{ id: "a", ruleName: "Low", sounding: true, sound: "urgent" }];
    const stop = vi.fn();
    const playback = (done: Promise<void>, stopped = () => {}) => ({
      done,
      stop: stopped,
      stopUpTo: () => {},
    });
    audio.startAlarmSound
      .mockReturnValueOnce(playback(Promise.resolve()))
      .mockReturnValueOnce(playback(new Promise(() => {}), stop));
    await render(ClockFaceView);
    await browserPage.getByRole("button", { name: /Sound on this screen/ }).click();
    await vi.waitFor(() => expect(audio.startAlarmSound).toHaveBeenCalledTimes(2));
    expect(stop).not.toHaveBeenCalled();

    store.alerts = [];

    await vi.waitFor(() => expect(stop).toHaveBeenCalledOnce());
  });

  it("counts up an alarm's age while the polls bring the same alarm", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    face.settings = { showAlerts: true };
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(new Date("2026-11-30T10:02:00Z"));
    const alarm = {
      id: "a",
      ruleName: "Low",
      severity: "critical",
      startedAt: "2026-11-30T10:00:00Z",
    };
    store.alerts = [alarm];
    await render(ClockFaceView);
    await expect.element(browserPage.getByText("2m ago", { exact: true })).toBeVisible();

    store.alerts = [{ ...alarm }];
    await vi.advanceTimersByTimeAsync(60_000);

    await expect.element(browserPage.getByText("3m ago", { exact: true })).toBeVisible();
  });

  it("says the clock cannot be found, in place of the face, and lets the screen sleep", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    store.missing = true;
    const request = vi.fn(async () => {
      throw new Error("a missing clock asks for no wake lock");
    });
    const original = Object.getOwnPropertyDescriptor(navigator, "wakeLock");
    Object.defineProperty(navigator, "wakeLock", { configurable: true, value: { request } });
    try {
      await render(ClockFaceView);

      await expect.element(browserPage.getByText("This clock cannot be found.")).toBeVisible();
      await expect
        .element(browserPage.getByText(words("ask the owner of the clock for a new link")))
        .toBeVisible();
      expect(browserPage.getByRole("button", { name: /Sound on this screen/ }).query()).toBeNull();
      expect(request).not.toHaveBeenCalled();
    } finally {
      if (original) Object.defineProperty(navigator, "wakeLock", original);
      else Reflect.deleteProperty(navigator, "wakeLock");
    }
  });

  it.each([
    ["a 404 that does not name the face", rejected(404)],
    ["a server error", rejected(502)],
  ])(
    "tries the first load again after %s, and shows the face once it loads",
    async (_, failure) => {
      page.data.effectivePermissions = ["glucose.read"];
      vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
      try {
        const query = faceAnswers(
          { fail: failure },
          { face: { id: "f", config: { rows: [], settings: {} } } }
        );
        await render(ClockFaceView);

        await expect.element(browserPage.getByTestId("clock-load-failed")).toBeVisible();
        expect(browserPage.getByText("This clock cannot be found.").query()).toBeNull();

        await vi.advanceTimersByTimeAsync(10_000);
        await expect.element(browserPage.getByRole("button", { name: "Back" })).toBeInTheDocument();
        expect(query.refresh).toHaveBeenCalledOnce();
      } finally {
        vi.useRealTimers();
      }
    }
  );

  it("schedules no new try when the first load fails after the page has gone", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    const logged = vi.spyOn(console, "error").mockImplementation(() => {});
    try {
      let failRead: (reason: unknown) => void = () => {};
      const inFlight = new Promise<never>((_, reject) => (failRead = reject));
      const query = createQueryResource(() => inFlight);
      vi.spyOn(query, "refresh");
      remote.getById.mockReturnValue(query);
      const view = await render(ClockFaceView);
      await vi.waitFor(() => expect(remote.getById).toHaveBeenCalledOnce());

      view.unmount();
      const timersAfterUnmount = vi.getTimerCount();
      failRead(rejected(502));
      await vi.advanceTimersByTimeAsync(0);

      expect(logged).not.toHaveBeenCalled();
      expect(vi.getTimerCount()).toBe(timersAfterUnmount);
      await vi.advanceTimersByTimeAsync(60_000);
      expect(query.refresh).not.toHaveBeenCalled();
      expect(remote.getById).toHaveBeenCalledOnce();
    } finally {
      logged.mockRestore();
      vi.useRealTimers();
    }
  });

  it("says at once that a clock the API does not know cannot be found, and asks again each minute", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      const query = faceAnswers(
        { fail: rejected(404, "clock_face_not_found") },
        { fail: rejected(404, "clock_face_not_found") },
        { face: { id: "f", config: { rows: [], settings: {} } } }
      );
      await render(ClockFaceView);

      await expect.element(browserPage.getByText("This clock cannot be found.")).toBeVisible();
      await vi.advanceTimersByTimeAsync(10_000);
      expect(query.refresh).not.toHaveBeenCalled();

      await vi.advanceTimersByTimeAsync(50_000);
      expect(query.refresh).toHaveBeenCalledOnce();
      await expect.element(browserPage.getByText("This clock cannot be found.")).toBeVisible();

      await vi.advanceTimersByTimeAsync(60_000);
      await expect.element(browserPage.getByRole("button", { name: "Back" })).toBeInTheDocument();
      expect(browserPage.getByText("This clock cannot be found.").query()).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it("shows no sound controls in the companion's overlay, which takes no presses", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    face.settings = { showAlerts: true };
    localStorage.setItem("nocturne:clock-sound-on", "on");
    page.url = new URL("http://localhost/clock/11111111-1111-1111-1111-111111111111?embed=1");
    await render(ClockFaceView);

    await vi.waitFor(() => expect(document.querySelector(".animate-spin")).toBeNull());
    expect(browserPage.getByRole("button", { name: "Start the sound again" }).query()).toBeNull();
    expect(browserPage.getByRole("button", { name: /Sound on this screen/ }).query()).toBeNull();
  });

  it("gives the hidden bar back to the keyboard after a tap", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    await render(ClockFaceView);
    const nav = browserPage.getByTestId("clock-nav");
    await expect.element(nav).toHaveAttribute("data-revealed", "false");

    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      document.body.dispatchEvent(
        new PointerEvent("pointerdown", { pointerType: "touch", bubbles: true })
      );
      await vi.advanceTimersByTimeAsync(5000);
      await expect.element(nav).toHaveAttribute("data-revealed", "false");
      expect(nav.element().hasAttribute("inert")).toBe(true);
    } finally {
      vi.useRealTimers();
    }

    await userEvent.keyboard("{Tab}");
    await expect.element(browserPage.getByRole("button", { name: "Back" })).toHaveFocus();
    expect(nav.element().hasAttribute("inert")).toBe(false);
    await vi.waitFor(() => expect(getComputedStyle(nav.element()).opacity).toBe("1"));
  });
});
