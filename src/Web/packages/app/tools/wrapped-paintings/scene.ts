// The sky's painted horizon, after water-ui's report header wash: loose passes laid wet into wet
// from the bottom up, a ridge of short strokes for far hills, water dropped back in to bloom,
// then dried. It is atmosphere only; it never carries data.
import type { PaletteId, WasmModule } from "water-ui";

type Role = "base_wash" | "shadow";

interface SceneDocument {
  palette: { name: string; entries: { role: string; pigment: unknown }[] };
  [key: string]: unknown;
}

const INTENSITY = 0.7;
const conc = (share: number) => share * (0.4 + INTENSITY * 0.857);
const water = (share: number) => share * (0.8 + INTENSITY * 0.3);

function seeded(seed: number) {
  let x = seed % 2147483647 || 1;
  return () => ((x = (x * 16807) % 2147483647) - 1) / 2147483646;
}

function simResolution(longEdgePx: number) {
  return Math.min(512, Math.max(64, Math.ceil(longEdgePx / 32) * 32));
}

export interface HorizonOptions {
  palette: PaletteId;
  seed?: number;
  dpr?: number;
}

export function horizonScene(
  module: Pick<WasmModule, "catalogueScene">,
  width: number,
  height: number,
  { palette, seed = 7, dpr = 1 }: HorizonOptions
): string {
  const pxW = Math.max(1, Math.round(width * dpr));
  const pxH = Math.max(1, Math.round(height * dpr));
  const sim = simResolution(Math.max(pxW, pxH));
  const doc: SceneDocument = JSON.parse(
    module.catalogueScene("avatar-wash", seed, palette, INTENSITY, "large", "dark", sim)
  );

  const roles: Role[] = ["base_wash", "shadow"];
  const entries = roles
    .map((role) => doc.palette.entries.find((e) => e.role === role) ?? doc.palette.entries[0]!)
    .filter((e, i, all) => all.indexOf(e) === i);
  const pigmentOf = (role: Role) =>
    Math.max(
      0,
      entries.findIndex((e) => e.role === role)
    );

  const random = seeded(seed * 7919 + 7);
  const between = (lo: number, hi: number) => lo + random() * (hi - lo);
  const short = Math.min(width, height);
  const pt = (x: number, y: number): [number, number] => [
    Math.min(1, Math.max(0, x / width)),
    Math.min(1, Math.max(0, y / height)),
  ];
  const rad = (r: number) => r / short;
  const events: { at_tick: number; op: unknown }[] = [];
  let last = 0;

  /** A pass from (x0,y) to (x1,y) bowing by `sag`, laid over `ticks` ticks from `start`. */
  const pass = (
    start: number,
    x0: number,
    x1: number,
    y: number,
    radius: number,
    sag: number,
    pigment: number,
    load: number,
    ticks = 20
  ) => {
    const path = Array.from({ length: 6 }, (_, s) => {
      const t = s / 5;
      return pt(
        x0 + (x1 - x0) * t,
        y + sag * Math.sin(Math.PI * t) + between(-0.02, 0.02) * height
      );
    });
    events.push({
      at_tick: start,
      op: {
        water: {
          path,
          radius: [rad(radius * 1.4), rad(radius * 1.2)],
          water: water(1.1),
          softness: 0.85,
        },
      },
    });
    for (let s = 0; s < ticks; s++) {
      events.push({
        at_tick: start + 1 + s,
        op: {
          brush: {
            path,
            radius: [rad(radius), rad(radius * 0.8)],
            pigment,
            concentration: conc(0.32 * load),
            water: water(1),
            softness: 0.75,
            span: [s / ticks, (s + 1) / ticks],
          },
        },
      });
    }
    last = Math.max(last, start + ticks + 1);
  };
  const bloom = (at: number, x: number, y: number, r: number) => {
    events.push({
      at_tick: at,
      op: {
        water: { path: [pt(x, y)], radius: [rad(r), rad(r)], water: water(0.7), softness: 0.6 },
      },
    });
    last = Math.max(last, at);
  };

  const bands = 4;
  for (let i = 0; i < bands; i++) {
    const y = height * (0.97 - (i / bands) * 0.36) + between(-0.03, 0.03) * height;
    const role: Role = i < 2 ? "shadow" : "base_wash";
    pass(
      1 + i * 3,
      -0.05 * width,
      1.05 * width,
      y,
      between(0.11, 0.15) * height,
      between(-0.05, 0.05) * height,
      pigmentOf(role),
      1
    );
  }
  let x = -0.08 * width;
  let tick = 1 + bands * 3;
  while (x < width) {
    const span = between(0.16, 0.32) * width;
    const y = height * between(0.46, 0.62);
    pass(
      tick,
      x,
      x + span,
      y,
      between(0.12, 0.18) * height,
      -between(0.02, 0.07) * height,
      pigmentOf("base_wash"),
      between(0.45, 0.8),
      14
    );
    x += span * between(0.55, 0.8);
    tick += 2;
  }
  for (let i = 0; i < 6; i++) {
    bloom(
      last + 18 + i * 2,
      between(0.05, 0.95) * width,
      between(0.3, 0.5) * height,
      between(0.05, 0.1) * height
    );
  }

  const dryAt = last + 60;
  const total = dryAt + 100;
  events.push({ at_tick: dryAt, op: { dry: { rate: 3 } } });
  events.push({ at_tick: dryAt, op: { settle: { share: 2.5 / 100 } } });
  events.push({ at_tick: total, op: "dry_all" });

  return JSON.stringify({
    ...doc,
    id: `wrapped-horizon-${palette}-${seed}`,
    size_hint: [pxW, pxH],
    seed,
    sim_resolution: sim,
    palette: { name: doc.palette.name, entries },
    timeline: { total_ticks: total, events },
  });
}
