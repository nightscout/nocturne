import { render } from "vitest-browser-svelte";
import { beforeAll, describe, expect, it } from "vitest";
import ChapterClock from "./ChapterClock.svelte";

import montserrat from "../../../../../static/fonts/Montserrat-VariableFont_wght.ttf?url";

const digits = () => [...document.querySelectorAll<HTMLElement>(".digit")];

/**
 * How much wider digit `d` is than `box`. Page text can round a digit to a whole px; a canvas does
 * not.
 */
function overhang(d: string, box: HTMLElement): number {
  const style = getComputedStyle(box);
  const g = document.createElement("canvas").getContext("2d")!;
  g.font = `${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
  return g.measureText(d).width - box.getBoundingClientRect().width;
}

describe("ChapterClock", () => {
  beforeAll(async () => {
    const face = new FontFace("Clock test wide", `url(${montserrat})`, { weight: "100 900" });
    document.fonts.add(await face.load());
  });

  it.each(["Cabin", "Clock test wide", "sans-serif", "serif", "monospace"])(
    "gives every digit its whole width in %s",
    async (font) => {
      const { container } = await render(ChapterClock, { time: "00:00" });
      container.style.fontFamily = `"${font}", ${font}`;
      await document.fonts.load(`600 22px "${font}"`, "0123456789");

      const [first, ...rest] = digits();
      for (const d of "0123456789") expect(overhang(d, first!), d).toBeLessThan(0.5);
      for (const box of rest)
        expect(box.getBoundingClientRect().width).toBe(first!.getBoundingClientRect().width);
    }
  );

  it("cuts the reel above and below a digit, and nothing at its sides", async () => {
    await render(ChapterClock, { time: "06:00" });
    const style = getComputedStyle(digits()[0]!);
    expect(style.overflowX).toBe("visible");
    expect(style.overflowY).toBe("clip");
  });
});
