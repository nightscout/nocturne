import { BodySite } from "#lib/api/index.js";

/**
 * The figure of the body map, drawn for Nocturne: one plain outline for the front and the back, and
 * one flat shape for each zone. It is a chart and no portrait, so it has no sex, age or face.
 *
 * Every shape is drawn for the half on the left of the picture and mirrored for the other half. On
 * the front that half is the right side of the body, as when you look at somebody. On the back it
 * is the left side.
 */
export const BODY_VIEWS = ["front", "back"] as const;
export type BodyView = (typeof BODY_VIEWS)[number];

export const FIGURE = { width: 220, height: 480 } as const;

/** Mirrors a shape to the other half of the figure. */
export const MIRROR = `matrix(-1 0 0 1 ${FIGURE.width} 0)`;

export const BODY_HALF =
  "M110 58 L101 58 L100 71 C96 80 80 80 68 85 C55 90 48 102 47 118 L38 176 L27 232 C20 246 17 262 24 274 C32 281 40 268 42 246 L53 190 L57 172 L67 126 L69 160 C70 180 62 200 60 226 C56 256 61 300 68 336 C69 346 65 356 64 374 C64 398 71 424 75 446 C71 456 59 462 61 469 C71 473 90 472 96 468 C97 456 97 448 97 440 C101 410 102 384 99 356 C98 346 102 338 103 326 L108 250 L110 246 Z";

export const HEAD = { cx: 110, cy: 34, rx: 19, ry: 25 } as const;

export interface ZoneShape {
  zone: BodySite;
  view: BodyView;
  d: string;
  mirrored: boolean;
}

/** A shape, with the zone it is on the left half of the picture and the one on the right half. */
const SHAPES: readonly [view: BodyView, left: BodySite, right: BodySite, d: string][] = [
  [
    "front",
    BodySite.FrontRightUpperChest,
    BodySite.FrontLeftUpperChest,
    "M107.5 88 L82 85 Q70 88 71 102 L73 122 Q92 132 107.5 124 Z",
  ],
  [
    "front",
    BodySite.SideRightUpperArm,
    BodySite.SideLeftUpperArm,
    "M65 90 Q52 96 51 118 L44 166 L55 169 L65 122 Z",
  ],
  [
    "front",
    BodySite.FrontRightForearm,
    BodySite.FrontLeftForearm,
    "M42 181 L52 184 L40 236 L31 233 Z",
  ],
  [
    "front",
    BodySite.SideRightUpperAbdomen,
    BodySite.SideLeftUpperAbdomen,
    "M73 128 L88 133 L88 170 L74 170 L73 160 Z",
  ],
  [
    "front",
    BodySite.FrontRightUpperAbdomen,
    BodySite.FrontLeftUpperAbdomen,
    "M92 134 Q100 134 107.5 130 L107.5 170 L92 170 Z",
  ],
  [
    "front",
    BodySite.SideRightLowerAbdomen,
    BodySite.SideLeftLowerAbdomen,
    "M74 174 L88 174 L88 222 L65 213 Q67 194 74 174 Z",
  ],
  [
    "front",
    BodySite.FrontRightLowerAbdomen,
    BodySite.FrontLeftLowerAbdomen,
    "M92 174 L107.5 174 L107.5 234 L92 224 Z",
  ],
  [
    "front",
    BodySite.SideRightUpperThigh,
    BodySite.SideLeftUpperThigh,
    "M65 220 L81 227 L81 276 L62 276 Q60 250 65 220 Z",
  ],
  [
    "front",
    BodySite.FrontRightUpperThigh,
    BodySite.FrontLeftUpperThigh,
    "M85 229 L105 242 L103 276 L85 276 Z",
  ],
  [
    "front",
    BodySite.SideRightLowerThigh,
    BodySite.SideLeftLowerThigh,
    "M62 280 L81 280 L81 328 L71 328 Q65 304 62 280 Z",
  ],
  [
    "front",
    BodySite.FrontRightLowerThigh,
    BodySite.FrontLeftLowerThigh,
    "M85 280 L103 280 L100 328 L85 328 Z",
  ],
  [
    "back",
    BodySite.BackLeftUpperArm,
    BodySite.BackRightUpperArm,
    "M65 90 Q52 96 51 118 L44 166 L55 169 L65 122 Z",
  ],
  [
    "back",
    BodySite.BackLeftLowerBack,
    BodySite.BackRightLowerBack,
    "M74 160 Q92 166 107.5 164 L107.5 204 Q88 200 67 204 Q74 184 74 160 Z",
  ],
  [
    "back",
    BodySite.BackLeftButtock,
    BodySite.BackRightButtock,
    "M66 208 Q88 204 107.5 209 L106 246 Q88 258 62 248 Q61 226 66 208 Z",
  ],
  [
    "back",
    BodySite.BackLeftCalf,
    BodySite.BackRightCalf,
    "M70 356 L96 356 Q99 384 96 408 L75 408 Q66 382 70 356 Z",
  ],
];

export const ZONE_SHAPES: readonly ZoneShape[] = SHAPES.flatMap(([view, left, right, d]) => [
  { zone: left, view, d, mirrored: false },
  { zone: right, view, d, mirrored: true },
]);

/** The middle of the box around a shape, in the picture. Every shape is given in absolute points. */
export function centerOf({ d, mirrored }: Pick<ZoneShape, "d" | "mirrored">): [number, number] {
  const numbers = d
    .split(/[^\d.]+/)
    .filter(Boolean)
    .map(Number);
  const middle = (values: number[]) => (Math.min(...values) + Math.max(...values)) / 2;
  const x = middle(numbers.filter((_, i) => i % 2 === 0));
  const y = middle(numbers.filter((_, i) => i % 2 === 1));
  return [mirrored ? FIGURE.width - x : x, y];
}
