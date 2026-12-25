import { describe, it, expect } from "vitest";
import type { ClockElement } from "#lib/api/index.js";
import { GlucoseStatus } from "@nocturne/api-client";
import {
  backgroundImageUrl,
  buildStyleString,
  clockBackgroundStyle,
  getElementColor,
  isFilledByGlucose,
} from "./utils";

const dynamic = (): ClockElement => ({
  type: "sg",
  style: { color: "dynamic" },
});

describe("getElementColor", () => {
  it("paints a dynamic element in the neutral colour when the server gave no range", () => {
    expect(getElementColor(dynamic(), undefined, false)).toBe("var(--muted-foreground)");
    expect(getElementColor(dynamic(), GlucoseStatus.Stale, false)).toBe("var(--muted-foreground)");
    expect(getElementColor(dynamic(), GlucoseStatus.Unknown, false)).toBe(
      "var(--muted-foreground)"
    );
  });

  it("keeps a fixed colour whatever the reading", () => {
    const fixed: ClockElement = { type: "sg", style: { color: "#ff0000" } };
    expect(getElementColor(fixed, undefined, false)).toBe("#ff0000");
    expect(getElementColor(fixed, GlucoseStatus.Low, false)).toBe("#ff0000");
  });

  it("resolves the muted token to the theme's muted foreground", () => {
    const muted: ClockElement = { type: "delta", style: { color: "muted" } };
    expect(getElementColor(muted, undefined, false)).toBe("var(--muted-foreground)");
    expect(getElementColor(muted, GlucoseStatus.Low, false)).toBe("var(--muted-foreground)");
  });

  it.each([
    [GlucoseStatus.UrgentLow, "var(--glucose-very-low-text)"],
    [GlucoseStatus.Low, "var(--glucose-low-text)"],
    [GlucoseStatus.InRange, "var(--glucose-in-range-text)"],
    [GlucoseStatus.High, "var(--glucose-high-text)"],
    [GlucoseStatus.UrgentHigh, "var(--glucose-very-high-text)"],
  ])("paints a dynamic element with the server's %s range", (status, color) => {
    expect(getElementColor(dynamic(), status, false)).toBe(color);
  });

  it("takes the ink of the range on a face filled with its colour", () => {
    expect(getElementColor(dynamic(), GlucoseStatus.UrgentLow, true)).toBe(
      "var(--glucose-very-low-foreground)"
    );
    expect(buildStyleString(dynamic(), GlucoseStatus.Low, 1, true)).toContain(
      "color: var(--glucose-low-foreground)"
    );
  });

  it("takes the default rather than emitting an unknown token as CSS", () => {
    const unknown: ClockElement = { type: "sg", style: { color: "subtle" } };
    expect(getElementColor(unknown, undefined, false)).toBe("#ffffff");
    expect(getElementColor({ type: "sg", style: {} }, undefined, false)).toBe("#ffffff");
  });

  it("does not resolve a token off the token map's prototype", () => {
    for (const inherited of ["constructor", "toString", "__proto__"]) {
      const element: ClockElement = { type: "sg", style: { color: inherited } };
      expect(getElementColor(element, undefined, false)).toBe("#ffffff");
    }
  });

  it("takes the default for a CSS colour that is not a hex literal", () => {
    for (const css of ["red", "rgb(255 0 0)", "hsl(0 100% 50%)"]) {
      const element: ClockElement = { type: "sg", style: { color: css } };
      expect(getElementColor(element, undefined, false)).toBe("#ffffff");
    }
  });
});

describe("buildStyleString", () => {
  it("scales the font size the caller renders at", () => {
    const element: ClockElement = { type: "sg", size: 20 };
    expect(buildStyleString(element, undefined, 2, false)).toContain("font-size: 40px");
    expect(buildStyleString(element, undefined, 0.8, false)).toContain("font-size: 16px");
  });

  it("sizes an element that carries no size off its type's default", () => {
    expect(buildStyleString({ type: "sg" }, undefined, 1, false)).toContain("font-size: 40px");
    expect(buildStyleString({ type: "age" }, undefined, 1, false)).toContain("font-size: 18px");
  });

  it("draws a change or an age saved too small at the smallest size a person reads", () => {
    for (const type of ["delta", "age"]) {
      expect(buildStyleString({ type, size: 8 }, undefined, 1, false)).toContain("font-size: 18px");
      expect(buildStyleString({ type, size: 30 }, undefined, 1, false)).toContain(
        "font-size: 30px"
      );
    }
    expect(buildStyleString({ type: "text", size: 8 }, undefined, 1, false)).toContain(
      "font-size: 8px"
    );
  });

  it("sizes an element of an unknown type off the global default", () => {
    expect(buildStyleString({ type: "wormhole" }, undefined, 1, false)).toContain(
      "font-size: 20px"
    );
  });

  it("colours a dynamic element by the server's range", () => {
    expect(buildStyleString(dynamic(), GlucoseStatus.High, 1, false)).toContain(
      "color: var(--glucose-high-text)"
    );
  });
});

describe("isFilledByGlucose", () => {
  it.each([
    ["coloured by glucose", { bgColor: true }, GlucoseStatus.Low, true],
    ["not coloured by glucose", { bgColor: false }, GlucoseStatus.Low, false],
    ["with no range to show", { bgColor: true }, GlucoseStatus.Stale, false],
    [
      "under an image",
      { bgColor: true, backgroundImage: "https://example.com/a.png" },
      GlucoseStatus.Low,
      false,
    ],
    [
      "whose image no screen loads",
      { bgColor: true, backgroundImage: "/a.png" },
      GlucoseStatus.Low,
      true,
    ],
  ])("answers for a face %s", (_, settings, status, filled) => {
    expect(isFilledByGlucose(settings, status)).toBe(filled);
  });
});

describe("clockBackgroundStyle", () => {
  const settings = { bgColor: true };

  it("takes the fallback, not a glucose colour, when the server gave no range", () => {
    for (const status of [undefined, GlucoseStatus.Stale, GlucoseStatus.Unknown]) {
      expect(clockBackgroundStyle(settings, status, "#0a0a0a")).toBe("background-color: #0a0a0a;");
    }
  });

  it("colours the face by the server's range", () => {
    expect(clockBackgroundStyle(settings, GlucoseStatus.Low, "#0a0a0a")).toBe(
      "background-color: var(--glucose-low);"
    );
  });

  it("takes the fallback when the face is not coloured by glucose", () => {
    expect(clockBackgroundStyle({}, GlucoseStatus.Low, "#0a0a0a")).toBe(
      "background-color: #0a0a0a;"
    );
    expect(clockBackgroundStyle(undefined, GlucoseStatus.Low, "#0a0a0a")).toBe(
      "background-color: #0a0a0a;"
    );
  });

  it("prefers a background image over either", () => {
    expect(
      clockBackgroundStyle(
        { bgColor: true, backgroundImage: "https://images.example/face.png" },
        GlucoseStatus.Low,
        "#0a0a0a"
      )
    ).toContain('background-image: url("https://images.example/face.png")');
  });
});

describe("backgroundImageUrl", () => {
  it.each([
    "http://images.example/face.png",
    "https:/images.example/face.png",
    "https:images.example/face.png",
    "https:///images.example/face.png",
    "https://name:word@images.example/face.png",
    "/face.png",
    "data:image/png;base64,AAAA",
    "javascript:alert(1)",
    "x); background: red",
    "",
    undefined,
  ])("does not load %s", (backgroundImage) => {
    expect(backgroundImageUrl({ backgroundImage })).toBeUndefined();
    expect(clockBackgroundStyle({ backgroundImage }, undefined, "black")).toBe(
      "background-color: black;"
    );
  });

  it.each([
    ["https://images.example/a b.png", "https://images.example/a%20b.png"],
    ["https://images.example/a).png?x=1;y", "https://images.example/a).png?x=1;y"],
    ['https://images.example/?q="); color: red', "https://images.example/?q=%22);%20color:%20red"],
  ])("quotes %s so that it stays one address", (backgroundImage, address) => {
    expect(clockBackgroundStyle({ backgroundImage }, undefined, "black")).toBe(
      `background-image: url("${address}"); background-size: cover; background-position: center;`
    );
  });

  it("keeps a backslash in the query from ending the string", () => {
    const backgroundImage = "https://images.example/?q=a\\";
    expect(clockBackgroundStyle({ backgroundImage }, undefined, "black")).toContain(
      'url("https://images.example/?q=a\\\\");'
    );
  });
});
