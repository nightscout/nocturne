import { describe, expect, it } from "vitest";
import { formatPlotSize, parsePlotSize, wideWindow } from "./plot-size";

describe("plot size cookie", () => {
  it("reads back what it writes, rounding to whole pixels", () => {
    const value = formatPlotSize({ width: 1203.6, height: 450, compact: false });
    expect(value).toBe("1204x450x0");
    expect(parsePlotSize(value)).toEqual({ width: 1204, height: 450, compact: false });
  });

  it("reads the compact flag", () => {
    expect(parsePlotSize("390x400x1")).toEqual({ width: 390, height: 400, compact: true });
  });

  it("reads the width of the window back, also beside a narrow card", () => {
    const value = formatPlotSize({ width: 460, height: 450, compact: true, wide: true });
    expect(value).toBe("460x450x1x1");
    expect(parsePlotSize(value)).toMatchObject({ compact: true, wide: true });
  });

  it.each([
    ["460x450x1x1", true],
    ["740x450x0x0", false],
    // Written before the window was: a card in its desktop layout is in a wide one.
    ["1204x450x0", true],
    ["390x400x1", false],
    [undefined, false],
    ["abc", false],
  ])("says of %s that the window is wide: %s", (value, wide) => {
    expect(wideWindow(value)).toBe(wide);
  });

  const IPHONE =
    "Mozilla/5.0 (iPhone; CPU iPhone OS 26_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Mobile/15E148 Safari/604.1";
  const ANDROID =
    "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Mobile Safari/537.36";
  const FIREFOX_ANDROID = "Mozilla/5.0 (Android 16; Mobile; rv:140.0) Gecko/140.0 Firefox/140.0";
  const DESKTOP =
    "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36";
  it.each([
    [undefined, IPHONE, false],
    [undefined, ANDROID, false],
    [undefined, FIREFOX_ANDROID, false],
    [undefined, DESKTOP, true],
    [undefined, null, false],
    ["390x400x1x0", DESKTOP, false],
    ["1130x450x0x1", IPHONE, true],
  ])("asks the browser only on a first visit: %s, %s", (value, userAgent, wide) => {
    expect(wideWindow(value, userAgent)).toBe(wide);
  });

  it.each([
    undefined,
    "",
    "abc",
    "1200x450",
    "1200x450x2",
    "1200x450x0x2",
    "50x450x0",
    "1200x5000x0",
    "1200x450x0; x",
  ])("refuses %s", (value) => {
    expect(parsePlotSize(value)).toBeNull();
  });
});
