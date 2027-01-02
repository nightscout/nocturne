import { describe, expect, it } from "vitest";
import { computerOf } from "./computer-of.js";

const WEBKIT = "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0";

describe("computerOf", () => {
  it.each([
    ["Windows", `Mozilla/5.0 (Windows NT 10.0; Win64; x64) ${WEBKIT} Safari/537.36`, "Win32", 0],
    ["Windows", `Mozilla/5.0 (Windows NT 10.0; Win64; x64) ${WEBKIT} Safari/537.36`, "Win32", 10],
    ["Mac", `Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) ${WEBKIT}`, "MacIntel", 0],
    ["Linux", `Mozilla/5.0 (X11; Linux x86_64) ${WEBKIT} Safari/537.36`, "Linux x86_64", 0],
    ["Linux", `Mozilla/5.0 (X11; Linux x86_64) ${WEBKIT} Safari/537.36`, "Linux x86_64", 10],
    ["Linux", "Mozilla/5.0 (X11; Linux aarch64; rv:140.0) Gecko/20100101", "Linux aarch64", 0],
    ["Linux", "Mozilla/5.0 (X11; Ubuntu; Linux x86_64; rv:140.0) Gecko", "Linux x86_64", 0],
  ])("finds %s in %s, %s, %i", (system, userAgent, platform, maxTouchPoints) => {
    const found = { Windows: "windows", Mac: "macos", Linux: "linux" }[system];
    expect(computerOf({ userAgent, platform, maxTouchPoints })).toBe(found);
  });

  it.each([
    [
      "an iPhone",
      "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) Mobile/15E148",
      "iPhone",
      5,
    ],
    ["an iPad", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) Version/18.0", "MacIntel", 5],
    ["an Android phone", `Mozilla/5.0 (Linux; Android 15; K) ${WEBKIT} Mobile`, "Linux aarch64", 5],
    ["an Android tablet", `Mozilla/5.0 (Linux; Android 15; K) ${WEBKIT}`, "Linux armv81", 5],
    ["the desktop site on Android", `Mozilla/5.0 (X11; Linux x86_64) ${WEBKIT}`, "Linux armv81", 5],
    ["a Chromebook", `Mozilla/5.0 (X11; CrOS x86_64 14541.0.0) ${WEBKIT}`, "Linux x86_64", 0],
    ["a TV", "Mozilla/5.0 (SMART-TV; LINUX; Tizen 9.0) AppleWebKit/537.36 TV", "Linux armv7l", 0],
    ["an empty name", "", "", 0],
  ])("finds no computer for %s", (_, userAgent, platform, maxTouchPoints) => {
    expect(computerOf({ userAgent, platform, maxTouchPoints })).toBeNull();
  });
});
