import { EventEmitter } from "node:events";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import browserConfig from "../vitest.browser.config.ts?raw";
import { awaitingFrameName, NAME_LIMIT_MS } from "./named-frame.js";

const NAME = "vitest-iframe";

function start({ name = "" } = {}) {
  const testFrame = { name };
  const frames = [{ name: "" }, testFrame];
  const page = Object.assign(new EventEmitter(), {
    frame: (wanted) => frames.find((frame) => frame.name === wanted) ?? null,
  });
  const vitestFrame = vi.fn(() => Promise.reject(new Error("Cannot find it")));
  const provider = awaitingFrameName({
    name: "playwright",
    providerFactory: () => ({
      page,
      getCommandsContext() {
        return { page: this.page, frame: vitestFrame };
      },
    }),
  });
  const context = provider.providerFactory({}).getCommandsContext("session");
  return { provider, context, page, testFrame, vitestFrame };
}

describe("the test frame of a browser test", () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it("is found at once when its name is known", async () => {
    const { context, page, testFrame, provider } = start({ name: NAME });

    await expect(context.frame()).resolves.toBe(testFrame);
    expect(page.listenerCount("framenavigated")).toBe(0);
    expect(provider.name).toBe("playwright");
  });

  it("is waited for when it is attached and its name is not known yet", async () => {
    const { context, page, testFrame, vitestFrame } = start();
    const found = context.frame();

    page.emit("framenavigated", {});
    await vi.advanceTimersByTimeAsync(NAME_LIMIT_MS - 1);
    testFrame.name = NAME;
    page.emit("framenavigated", testFrame);

    await expect(found).resolves.toBe(testFrame);
    expect(vitestFrame).not.toHaveBeenCalled();
    expect(page.listenerCount("framenavigated")).toBe(0);
    expect(vi.getTimerCount()).toBe(0);
  });

  it("fails with Vitest's own error when it never comes", async () => {
    const { context, page } = start();
    const failed = expect(context.frame()).rejects.toThrow("Cannot find it");

    await vi.advanceTimersByTimeAsync(NAME_LIMIT_MS);

    await failed;
    expect(page.listenerCount("framenavigated")).toBe(0);
  });

  it("is not waited for once the page has closed", async () => {
    const { context, page } = start();
    const failed = expect(context.frame()).rejects.toThrow("Cannot find it");

    page.emit("close");

    await failed;
    expect(vi.getTimerCount()).toBe(0);
    expect(page.eventNames()).toEqual([]);
  });

  it("is looked for this way by the browser tests", () => {
    expect(browserConfig).toMatch(/provider: awaitingFrameName\(playwright\(\)\)/);
  });
});
