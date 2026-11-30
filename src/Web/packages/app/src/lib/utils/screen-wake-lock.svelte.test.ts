import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ScreenWakeLock, requestScreenWakeLock } from "./screen-wake-lock.svelte.js";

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

  it("asks again at once when the browser lets go of the lock while the page is shown", async () => {
    const lock = new ScreenWakeLock();
    lock.start();
    await settle();
    const first = await request.mock.results[0].value;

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

    await first.release();
    await settle();

    expect(lock.status).toBe("refused");
    lock.stop();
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
