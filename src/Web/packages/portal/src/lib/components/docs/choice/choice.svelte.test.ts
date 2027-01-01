import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { hosting } from "../hosting/hosting.svelte.js";
import { DocsChoice } from "./choice.svelte.js";

const KEY = "nocturne-docs:hosting";
const PATHS = ["managed", "self-host"] as const;
const newChoice = (suggest?: () => "managed" | null) => new DocsChoice(KEY, PATHS, suggest);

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

function blockedStorage(): Storage {
  const blocked = () => {
    throw new DOMException("blocked", "SecurityError");
  };
  return { ...memoryStorage(), getItem: blocked, setItem: blocked };
}

beforeEach(() => {
  vi.stubGlobal("localStorage", memoryStorage());
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("DocsChoice", () => {
  it("shows both paths until the reader chooses", () => {
    const choice = newChoice();
    expect(choice.current).toBeNull();
    expect(choice.shows("managed")).toBe(true);
    expect(choice.shows("self-host")).toBe(true);
  });

  it("shows only the chosen path once the reader chooses", () => {
    const choice = newChoice();
    choice.choose("managed");
    expect(choice.shows("managed")).toBe(true);
    expect(choice.shows("self-host")).toBe(false);
  });

  it("always shows content that is for neither path", () => {
    const choice = newChoice();
    choice.choose("self-host");
    expect(choice.shows(undefined)).toBe(true);
  });

  it("remembers the choice for the next page", () => {
    newChoice().choose("self-host");
    expect(localStorage.getItem(KEY)).toBe("self-host");

    const next = newChoice();
    next.start();
    expect(next.started).toBe(true);
    expect(next.current).toBe("self-host");
  });

  it("ignores a stored value that is not a path", () => {
    localStorage.setItem(KEY, "cloud");
    const choice = newChoice();
    choice.start();
    expect(choice.started).toBe(true);
    expect(choice.current).toBeNull();
  });

  it("reads storage only on the first start", () => {
    const choice = newChoice();
    choice.start();
    localStorage.setItem(KEY, "managed");
    choice.start();
    expect(choice.current).toBeNull();
  });

  it("still works for the page load when storage is blocked", () => {
    vi.stubGlobal("localStorage", blockedStorage());
    const choice = newChoice();
    choice.start();
    expect(choice.started).toBe(true);
    choice.choose("managed");
    expect(choice.current).toBe("managed");
    expect(choice.shows("self-host")).toBe(false);
  });

  it("shows content for several values when one of them is chosen", () => {
    const choice = newChoice();
    choice.choose("managed");
    expect(choice.shows(["managed", "self-host"])).toBe(true);
    expect(choice.shows(["self-host"])).toBe(false);
  });

  it("starts on the suggestion, and does not store it", () => {
    const choice = newChoice(() => "managed");
    choice.start();
    expect(choice.current).toBe("managed");
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it("prefers the stored choice to the suggestion", () => {
    localStorage.setItem(KEY, "self-host");
    const choice = newChoice(() => "managed");
    choice.start();
    expect(choice.current).toBe("self-host");
  });

  it("ignores a choice that is not one of its values", () => {
    const choice = newChoice();
    choice.choose("cloud");
    expect(choice.current).toBeNull();
    expect(localStorage.getItem(KEY)).toBeNull();
  });
});

it("keeps the choice of the hosting where earlier versions of the docs kept it", () => {
  localStorage.setItem(KEY, "managed");
  hosting.start();
  expect(hosting.current).toBe("managed");
});
