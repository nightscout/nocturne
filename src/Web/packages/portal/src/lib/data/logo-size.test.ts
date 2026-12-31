import { readdirSync, statSync } from "node:fs";
import { fileURLToPath } from "node:url";
import sharp from "sharp";
import { expect, it } from "vitest";

const LOGOS = fileURLToPath(new URL("../../../../app/static/logos/", import.meta.url));

// A page shows a logo at 48 px or less, and a social card at 220 px or less, so 256 px are enough. The
// limits leave room for a small file that would grow at that size, and for the most detailed logo.
it("ships no logo that is much larger than its tile", async () => {
  const files = readdirSync(LOGOS).filter((file) => /\.(png|jpe?g|webp)$/.test(file));
  expect(files).toContain("slack.png");

  const logos = await Promise.all(
    files.map(async (file) => {
      const { width, height } = await sharp(LOGOS + file).metadata();
      return { file, side: Math.max(width, height), kilobytes: statSync(LOGOS + file).size / 1000 };
    })
  );
  expect(logos.filter(({ side, kilobytes }) => side > 640 || kilobytes > 80)).toEqual([]);
});
