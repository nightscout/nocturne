import { afterEach, describe, expect, it, vi } from "vitest";
import { PAINT_SOURCES, readPaints, type Paint } from "./paints.js";

/** The colours the stub canvas knows; like a real one, it keeps its last fill for anything else. */
const PARSED: Record<string, [number, number, number]> = {
  "#fff": [255, 255, 255],
  "#ff0000": [255, 0, 0],
  "rgb(0 128 0)": [0, 128, 0],
  "oklch(0.7 0.1 250)": [90, 160, 220],
};

/** A document whose canvas parses the colours above, and a host with these custom properties. */
function stubDom(props: Record<string, string>, context = true) {
  let fill = "#fff";
  const probe = {
    clearRect: () => {},
    fillRect: () => {},
    get fillStyle() {
      return fill;
    },
    set fillStyle(css: string) {
      if (css in PARSED) fill = css;
    },
    getImageData: () => ({ data: [...PARSED[fill]!, 255] }),
  };
  vi.stubGlobal("document", {
    createElement: () => ({ getContext: () => (context ? probe : null) }),
  });
  vi.stubGlobal("getComputedStyle", () => ({
    getPropertyValue: (name: string) => props[name] ?? "",
  }));
}

const host = {} as Element;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("readPaints", () => {
  it("reads each paint's token from the host, in any colour syntax", () => {
    stubDom({
      "--glucose-in-range": " #ff0000 ",
      "--glucose-low": "rgb(0 128 0)",
      "--chapter-accent": "oklch(0.7 0.1 250)",
    });
    const paints = readPaints(host);

    expect(paints.range).toEqual([255, 0, 0]);
    expect(paints.low).toEqual([0, 128, 0]);
    expect(paints.accent).toEqual([90, 160, 220]);
  });

  it("gives every paint, and the fixed ones as they are", () => {
    stubDom({});
    const paints = readPaints(host);

    expect(Object.keys(paints).sort()).toEqual(Object.keys(PAINT_SOURCES).sort());
    for (const [paint, source] of Object.entries(PAINT_SOURCES) as [Paint, string | number[]][]) {
      if (typeof source !== "string") expect(paints[paint], paint).toEqual(source);
    }
  });

  it("draws white in the ink it is given, and the accent and gold half way to it", () => {
    stubDom({ "--chapter-accent": "#ff0000", "--glucose-in-range": "#ff0000" });
    const paints = readPaints(host, "rgb(0 128 0)");

    expect(paints.white).toEqual([0, 128, 0]);
    expect(paints.accent).toEqual([127.5, 64, 0]);
    expect(paints.gold).toEqual([127.5, 169, 60]);
    expect(paints.range).toEqual([255, 0, 0]);
  });

  it("reads an unset or unreadable token as white, not as the paint read before it", () => {
    stubDom({ "--glucose-in-range": "#ff0000", "--glucose-high": "not a colour" });
    const paints = readPaints(host);

    expect(paints.range).toEqual([255, 0, 0]);
    expect(paints.high).toEqual([255, 255, 255]);
    expect(paints.vhigh).toEqual([255, 255, 255]);
  });

  it("reads white when the browser gives no 2D context", () => {
    stubDom({ "--glucose-in-range": "#ff0000" }, false);
    expect(readPaints(host).range).toEqual([255, 255, 255]);
  });
});
