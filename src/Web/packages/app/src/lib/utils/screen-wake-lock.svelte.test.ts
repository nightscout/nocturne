import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  MAX_QUICK_RELEASES,
  QUICK_RELEASE_MS,
  REFUSED_RETRY_MS,
  RETRY_AFTER_MS,
  ScreenWakeLock,
  requestScreenWakeLock,
} from "./screen-wake-lock.svelte.js";

class FakeSentinel extends EventTarget {
  released = false;
  readonly type = "screen";
  onrelease = null;
  release = vi.fn(async () => {
    this.released = true;
    this.dispatchEvent(new Event("release"));
  });
}

let visibility: DocumentVisibilityState = "visible";
const request = vi.fn<() => Promise<FakeSentinel>>();
const originalWakeLock = Object.getOwnPropertyDescriptor(navigator, "wakeLock");

function setVisibility(state: DocumentVisibilityState) {
  visibility = state;
  document.dispatchEvent(new Event("visibilitychange"));
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

/** Lets the clock run past {@link QUICK_RELEASE_MS}, as a lock held for a while has. */
function holdLong() {
  const later = Date.now() + QUICK_RELEASE_MS;
  vi.spyOn(Date, "now").mockReturnValue(later);
}

beforeEach(() => {
  visibility = "visible";
  request.mockReset();
  request.mockImplementation(async () => new FakeSentinel());
  Object.defineProperty(navigator, "wakeLock", { configurable: true, value: { request } });
  vi.spyOn(document, "visibilityState", "get").mockImplementation(() => visibility);
});

afterEach(() => {
  vi.restoreAllMocks();
  if (originalWakeLock) Object.defineProperty(navigator, "wakeLock", originalWakeLock);
  else Reflect.deleteProperty(navigator, "wakeLock");
});

describe("ScreenWakeLock", () => {
  it("holds a screen wake lock once started", async () => {
    const lock = new ScreenWakeLock();
    lock.start();
    await settle();

    expect(request).toHaveBeenCalledWith("screen");
    expect(lock.status).toBe("held");
    lock.stop();
  });

  it("asks again when the page is shown after the browser let go of the lock as it was hidden", async () => {
    const lock = new ScreenWakeLock();
    lock.start();
    await settle();
    const first = await request.mock.results[0].value;

    visibility = "hidden";
    await first.release();
    setVisibility("hidden");
    expect(lock.status).toBe("waiting");
    expect(request).toHaveBeenCalledOnce();

    setVisibility("visible");
    await settle();

    expect(request).toHaveBeenCalledTimes(2);
    expect(lock.status).toBe("held");
    lock.stop();
  });

  it("asks again at once when the browser lets go of a lock it held a while, while the page is shown", async () => {
    const lock = new ScreenWakeLock();
    lock.start();
    await settle();
    const first = await request.mock.results[0].value;

    holdLong();
    await first.release();
    await settle();

    expect(request).toHaveBeenCalledTimes(2);
    expect(lock.status).toBe("held");
    lock.stop();
  });

  it("says the screen can sleep when asking again after a release is refused", async () => {
    const lock = new ScreenWakeLock();
    lock.start();
    await settle();
    const first = await request.mock.results[0].value;
    request.mockRejectedValueOnce(new DOMException("Battery saver", "NotAllowedError"));

    holdLong();
    await first.release();
    await settle();

    expect(lock.status).toBe("refused");
    lock.stop();
  });

  it("waits longer each time a lock is let go of soon after it was granted, then stops asking", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    const lock = new ScreenWakeLock();
    try {
      lock.start();
      await vi.advanceTimersByTimeAsync(0);

      for (let release = 1; release < MAX_QUICK_RELEASES; release++) {
        const held = await request.mock.results[release - 1].value;
        await held.release();
        expect(lock.status).toBe("waiting");
        const wait = RETRY_AFTER_MS * 2 ** (release - 1);
        await vi.advanceTimersByTimeAsync(wait - 1);
        expect(request).toHaveBeenCalledTimes(release);
        await vi.advanceTimersByTimeAsync(1);
        expect(request).toHaveBeenCalledTimes(release + 1);
      }

      const last = await request.mock.results[MAX_QUICK_RELEASES - 1].value;
      await last.release();
      await vi.advanceTimersByTimeAsync(REFUSED_RETRY_MS - 1);
      expect(lock.status).toBe("refused");
      expect(request).toHaveBeenCalledTimes(MAX_QUICK_RELEASES);

      setVisibility("visible");
      await vi.advanceTimersByTimeAsync(0);
      expect(request).toHaveBeenCalledTimes(MAX_QUICK_RELEASES + 1);
      expect(lock.status).toBe("held");
    } finally {
      lock.stop();
      vi.useRealTimers();
    }
  });

  it("asks again every few minutes while refused on a page that is never hidden", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    request.mockRejectedValue(new DOMException("Battery saver", "NotAllowedError"));
    const lock = new ScreenWakeLock();
    try {
      lock.start();
      await vi.advanceTimersByTimeAsync(0);
      expect(lock.status).toBe("refused");

      await vi.advanceTimersByTimeAsync(REFUSED_RETRY_MS);
      expect(request).toHaveBeenCalledTimes(2);
      expect(lock.status).toBe("refused");

      request.mockImplementation(async () => new FakeSentinel());
      await vi.advanceTimersByTimeAsync(REFUSED_RETRY_MS);
      expect(request).toHaveBeenCalledTimes(3);
      expect(lock.status).toBe("held");

      await vi.advanceTimersByTimeAsync(REFUSED_RETRY_MS);
      expect(request).toHaveBeenCalledTimes(3);
    } finally {
      lock.stop();
      vi.useRealTimers();
    }
  });

  it("does not hold a lock the browser let go of while it answered", async () => {
    request.mockImplementationOnce(async () => {
      const sentinel = new FakeSentinel();
      sentinel.released = true;
      return sentinel;
    });
    const lock = new ScreenWakeLock();
    lock.start();
    await settle();

    expect(lock.status).toBe("waiting");
    lock.stop();
  });

  it("does not ask while the page is hidden", async () => {
    visibility = "hidden";
    const lock = new ScreenWakeLock();
    lock.start();
    await settle();

    expect(request).not.toHaveBeenCalled();
    lock.stop();
  });

  it("says the lock was refused, without an error, and asks again when the page is shown", async () => {
    request.mockRejectedValueOnce(new DOMException("Battery saver", "NotAllowedError"));
    const lock = new ScreenWakeLock();
    lock.start();
    await settle();

    expect(lock.status).toBe("refused");

    setVisibility("visible");
    await settle();
    expect(lock.status).toBe("held");
    lock.stop();
  });

  it("says a browser without the API cannot keep the screen on", () => {
    Reflect.deleteProperty(navigator, "wakeLock");
    const inherited = Object.getOwnPropertyDescriptor(Navigator.prototype, "wakeLock");
    Reflect.deleteProperty(Navigator.prototype, "wakeLock");
    const lock = new ScreenWakeLock();
    try {
      lock.start();

      expect(lock.status).toBe("unsupported");
    } finally {
      lock.stop();
      if (inherited) Object.defineProperty(Navigator.prototype, "wakeLock", inherited);
    }
  });

  it("lets go of the lock when stopped, and asks for none after", async () => {
    const lock = new ScreenWakeLock();
    lock.start();
    await settle();
    const sentinel = await request.mock.results[0].value;

    lock.stop();
    setVisibility("visible");
    await settle();

    expect(sentinel.release).toHaveBeenCalledOnce();
    expect(request).toHaveBeenCalledOnce();
  });
});

describe("requestScreenWakeLock", () => {
  it("passes on an error that is not the browser's refusal", async () => {
    request.mockRejectedValueOnce(new TypeError("broken"));

    await expect(requestScreenWakeLock()).rejects.toThrow("broken");
  });
});
