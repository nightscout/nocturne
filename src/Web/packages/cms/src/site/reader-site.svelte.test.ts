import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ReaderSite, type ReaderSiteOptions } from "./reader-site.svelte.js";

const KEY = "test:site";

function memoryStorage(): Storage {
  const values = new Map<string, string>();
  return {
    getItem: (key) => values.get(key) ?? null,
    setItem: (key, value) => void values.set(key, value),
    removeItem: (key) => void values.delete(key),
    clear: () => values.clear(),
    key: () => null,
    get length() {
      return values.size;
    },
  };
}

const site = (options: Partial<ReaderSiteOptions> = {}) =>
  new ReaderSite({ placeholder: "nocturne.example.com", storageKey: KEY, ...options });

beforeEach(() => {
  vi.stubGlobal("localStorage", memoryStorage());
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("ReaderSite", () => {
  it("does not take an example of the docs for a domain, and does not keep it", () => {
    const s = site({ examples: ["yourname.example.org"] });
    for (const value of ["yourname.example.org", "https://app.yourname.example.org/"]) {
      s.set(value);
      expect(s.host, value).toBeNull();
      expect(localStorage.getItem(KEY), value).toBeNull();
    }
    s.set("myyourname.example.org");
    expect(s.host).toBe("myyourname.example.org");
  });

  it("has no host until the reader gives a valid domain", () => {
    const s = site();
    expect(s.host).toBeNull();
    expect(s.shown).toBe("nocturne.example.com");

    s.set("https://Rhys.Nocturne.run/");
    expect(s.host).toBe("rhys.nocturne.run");
    expect(s.shown).toBe("rhys.nocturne.run");
    expect(s.shownPattern).toBe("rhys[.]nocturne[.]run");
  });

  it("reads a bare name as a site under the base domain", () => {
    const s = site({ placeholder: "your-name.nocturne.run", baseDomain: "nocturne.run" });
    s.set("rhys");
    expect(s.host).toBe("rhys.nocturne.run");
    expect(localStorage.getItem(KEY)).toBe("rhys.nocturne.run");
  });

  it("does not take a bare name without a base domain", () => {
    const s = site();
    s.set("rhys");
    expect(s.host).toBeNull();
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it("keeps a valid domain for a later visit, and never an invalid one", () => {
    site().set("example.com");
    site().set("192.168.1.5");
    site().set("http://example.com:8080");
    expect(localStorage.getItem(KEY)).toBe("example.com");

    const later = site();
    later.start();
    expect(later.host).toBe("example.com");
  });

  it("keeps the port for a link, and leaves it out of the name for a command", () => {
    site({ examples: ["yourname.example.org"] }).set("https://example.com:8443/setup");
    const s = site({ examples: ["yourname.example.org"] });
    s.start();
    expect(s.address).toBe("example.com:8443");
    expect(s.shownAddress).toBe("example.com:8443");
    expect(s.url("/alerts", "link", "alerts")).toMatch(/^https:\/\/example\.com:8443\/alerts\?/);
    expect(s.host).toBe("example.com");
    expect(s.shown).toBe("example.com");
    expect(s.shownPattern).toBe("example[.]com");
    s.set("yourname.example.org:8443");
    expect(s.isExample).toBe(true);
    expect(s.address).toBeNull();
  });

  it("forgets the domain when cleared", () => {
    const s = site();
    s.set("example.com");
    s.clear();

    expect(s.input).toBe("");
    expect(s.host).toBeNull();
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it("forgets the domain when the field is emptied", () => {
    const s = site();
    s.set("example.com");
    s.set("  ");
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it("adds UTM parameters only to the reader site", () => {
    const s = site();
    expect(s.url("/alerts", "link", "alerts")).toBe("https://nocturne.example.com/alerts");

    s.set("example.com");
    expect(s.url("/alerts", "link", "alerts")).toBe(
      "https://example.com/alerts?utm_source=docs&utm_medium=link&utm_content=alerts"
    );
  });

  it("reveals the field and puts the cursor in it", async () => {
    const reveal = vi.fn();
    const s = site({ reveal });
    const focus = vi.fn();
    s.field = { focus } as unknown as HTMLInputElement;

    await s.focus();

    expect(reveal).toHaveBeenCalledOnce();
    expect(focus).toHaveBeenCalledOnce();
  });

  it("works when the browser blocks storage", () => {
    vi.stubGlobal("localStorage", {
      getItem: () => {
        throw new Error("blocked");
      },
      setItem: () => {
        throw new Error("blocked");
      },
      removeItem: () => {
        throw new Error("blocked");
      },
    });
    const s = site();

    expect(() => s.start()).not.toThrow();
    expect(() => s.set("example.com")).not.toThrow();
    expect(() => s.clear()).not.toThrow();
  });
});
