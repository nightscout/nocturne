import { afterEach, describe, expect, it, vi } from "vitest";
import {
  TITLE_FAVICON_STORAGE_KEY,
  defaultTitleFaviconSettings,
  loadTitleFaviconSettings,
} from "./title-favicon-settings.js";

function stubStorage(stored: string | null) {
  vi.stubGlobal("localStorage", {
    getItem: (key: string) => (key === TITLE_FAVICON_STORAGE_KEY ? stored : null),
  });
}

describe("loadTitleFaviconSettings", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("returns the defaults when nothing is stored", () => {
    stubStorage(null);

    expect(loadTitleFaviconSettings()).toEqual(defaultTitleFaviconSettings());
  });

  it("lays stored settings over the defaults", () => {
    stubStorage(JSON.stringify({ showDelta: true, customPrefix: "Mine" }));

    expect(loadTitleFaviconSettings()).toEqual({
      ...defaultTitleFaviconSettings(),
      showDelta: true,
      customPrefix: "Mine",
    });
  });

  it("falls back to the defaults when the stored value is not JSON", () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    stubStorage("{not json");

    expect(loadTitleFaviconSettings()).toEqual(defaultTitleFaviconSettings());
  });

  it("returns the defaults where there is no localStorage", () => {
    vi.stubGlobal("localStorage", undefined);

    expect(loadTitleFaviconSettings()).toEqual(defaultTitleFaviconSettings());
  });
});
