import { readdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import sharp from "sharp";
import { expect, it } from "vitest";

const LOGOS = fileURLToPath(new URL("../../../../app/static/logos/", import.meta.url));

// A page shows a logo at 48 px or less, and a social card at 220 px or less, so 256 px are enough. The
// limit leaves room for a small file that would grow at that size.
it("ships no logo that is much larger than its tile", async () => {
  const files = readdirSync(LOGOS).filter((file) => /\.(png|jpe?g|webp)$/.test(file));
  expect(files).toContain("slack.png");

  const sizes = await Promise.all(
    files.map(async (file) => ({ file, ...(await sharp(LOGOS + file).metadata()) }))
  );
  expect(
    sizes
      .filter(({ width, height }) => Math.max(width, height) > 640)
      .map(({ file, width, height }) => `${file}: ${width} x ${height}`)
  ).toEqual([]);
});
