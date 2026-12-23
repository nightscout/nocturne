/* eslint-disable security/detect-non-literal-fs-filename -- a developer tool; every path is its own */
// Paints the watercolours of Wrapped into src/lib/components/wrapped/engine/paintings. Run it from
// packages/app after a change to scene.ts or to water-ui's engine:
//
//   pnpm --filter water-ui build:wasm && node tools/wrapped-paintings/bake.mjs
//
// The painting runs natively on any Vulkan, Metal or D3D12 adapter, a software one included.
import { execFileSync } from "node:child_process";
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { createCanvas, loadImage } from "@napi-rs/canvas";
import * as water from "../../../../vendor/water-ui/packages/water-ui/src/wasm/water_ui.js";
import { horizonScene } from "./scene.ts";

const path = (relative) => fileURLToPath(new URL(relative, import.meta.url));
const waterUi = path("../../../../vendor/water-ui/");
const out = path("../../src/lib/components/wrapped/engine/paintings/");

/** Screen pixels to a CSS pixel. */
const DPR = 2;
/** The box of `.horizon` in Sky.svelte on a 16:9 desktop, in CSS px. */
const HORIZON = { width: 1536, height: 192 };
/** The horizon's image, at 1x its box: the wash is soft, so 2x costs four times the bytes unseen. */
const HORIZON_IMAGE = { w: HORIZON.width, h: HORIZON.height };
/** The disc on the crew slide, in CSS px. */
const DISC = 72;
/** Seeds whose wash is dark enough for the white initial over it. */
const DISC_SEEDS = [2, 6, 12, 8, 10, 15];

water.initSync({
  module: readFileSync(join(waterUi, "packages/water-ui/src/wasm/water_ui_bg.wasm")),
});

const horizons = ["dusk", "moonlight", "slate", "water", "ember"].map((palette) => ({
  name: `horizon-${palette}`,
  ...HORIZON_IMAGE,
  scene: horizonScene(water, HORIZON.width, HORIZON.height, {
    palette,
    dpr: DPR,
  }),
}));
const crew = DISC_SEEDS.map((seed, i) => ({
  name: `crew-${i + 1}`,
  w: DISC * DPR,
  h: DISC * DPR,
  scene: water.catalogueScene("avatar-wash", seed, "ember", 0.7, "medium", "dark", 0),
}));

const work = mkdtempSync(join(tmpdir(), "wrapped-paintings-"));
mkdirSync(out, { recursive: true });
try {
  for (const { name, w, h, scene } of [...horizons, ...crew]) {
    const file = join(work, `${name}.json`);
    writeFileSync(file, scene);
    const last = String(JSON.parse(scene).timeline.total_ticks).padStart(3, "0");
    const example = ["run", "--release", "-p", "water-ui-wasm", "--example", "bloom_frames"];
    execFileSync("cargo", [...example, "--", "render", file, work, `${w}`, `${h}`, last], {
      cwd: waterUi,
      stdio: ["ignore", "ignore", "inherit"],
    });
    const canvas = createCanvas(w, h);
    canvas.getContext("2d").drawImage(await loadImage(join(work, `t${last}.png`)), 0, 0);
    const image = canvas.toBuffer("image/webp", 80);
    writeFileSync(join(out, `${name}.webp`), image);
    console.log(`${name}.webp ${(image.length / 1024).toFixed(1)} KB`);
  }
} finally {
  rmSync(work, { recursive: true });
}
