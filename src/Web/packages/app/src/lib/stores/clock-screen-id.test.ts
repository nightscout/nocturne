import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const pageLoad = async () => {
  vi.resetModules();
  return (await import("./clock-screen-id")).clockScreenId;
};

describe("clockScreenId", () => {
  const kept = new Map<string, string>();
  beforeEach(() => {
    kept.clear();
    vi.stubGlobal("sessionStorage", {
      getItem: (key: string) => kept.get(key) ?? null,
      setItem: (key: string, value: string) => void kept.set(key, value),
    });
  });
  afterEach(() => vi.unstubAllGlobals());

  it("is the same through a reload, and another in another tab", async () => {
    const first = (await pageLoad())();
    expect(first).toMatch(/^[0-9a-f-]{36}$/);
    expect((await pageLoad())()).toBe(first);

    kept.clear();
    expect((await pageLoad())()).not.toBe(first);
  });

  it("stays the same for the page when the browser refuses storage", async () => {
    vi.stubGlobal("sessionStorage", {
      getItem: () => {
        throw new DOMException("refused");
      },
    });
    const id = await pageLoad();

    expect(id()).toMatch(/^[0-9a-f-]{36}$/);
    expect(id()).toBe(id());
  });
});
