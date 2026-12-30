import { BodySite } from "#lib/api/index.js";

/**
 * The figure of the body map, drawn for Nocturne: one plain outline for the front and the back, and
 * one flat shape for each zone. It is a chart and no portrait, so it has no sex, age or face. AAPS
 * sends and reads the same zones, so each one is where AAPS has it: a site must not move between
 * the two. The legs stop below the knee, as no zone is lower.
 *
 * Every shape is drawn for the half on the left of the picture and mirrored for the other half. On
 * the front that half is the right side of the body, as when you look at somebody. On the back it
 * is the left side.
 */
export const BODY_VIEWS = ["front", "back"] as const;
export type BodyView = (typeof BODY_VIEWS)[number];

export const FIGURE = { width: 160, height: 372 } as const;

/** Mirrors a shape to the other half of the figure. */
export const MIRROR = `matrix(-1 0 0 1 ${FIGURE.width} 0)`;

export const BODY_HALF =
  "M80 54 L71 54 L70 71 C66 79 52 81 40 86 C27 91 21 102 20 118 L16 172 L12 220 C10 234 5 250 9 261 C16 270 23 258 25 240 L33 176 L39 128 L41 152 C41 166 41 172 40 181 C40 196 35 212 33 232 C30 246 30 262 31 278 C32 300 35 322 39 342 C40 352 37 362 37 374 L62 374 C62 362 61 352 63 342 L75 256 Q77 252 80 252 Z";

export const HEAD = { cx: 80, cy: 32, rx: 18, ry: 24 } as const;

/** The mark of the navel, in the middle of a circle that belongs to no zone. */
export const NAVEL = { cx: 80, cy: 208.5, mark: 1.75, free: 9 } as const;

/**
 * Where a tap selects a zone, a box around its shape: many shapes are too small for a finger. No
 * box reaches over the forearm or the hand, which are in no zone.
 */
export interface TouchArea {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface ZoneShape {
  zone: BodySite;
  view: BodyView;
  d: string;
  touch: TouchArea;
  mirrored: boolean;
}

/** A box on the left half, by its edges. */
const box = (left: number, top: number, right: number, bottom: number): TouchArea => ({
  x: left,
  y: top,
  width: right - left,
  height: bottom - top,
});

/** A shape, with the zone it is on the left half of the picture and the one on the right half. */
const SHAPES: readonly [
  view: BodyView,
  left: BodySite,
  right: BodySite,
  d: string,
  touch: TouchArea,
][] = [
  [
    "front",
    BodySite.FrontRightUpperChest,
    BodySite.FrontLeftUpperChest,
    "M47 100 C47 94 54 91 62 91 C70 91 76 94 76 99 C76 104 69 107 61 107 C53 107 47 105 47 100 Z",
    box(42, 82, 80, 126),
  ],
  [
    "front",
    BodySite.SideRightUpperArm,
    BodySite.SideLeftUpperArm,
    "M21 114 L28 114 L25.5 154 L18.5 154 Z",
    box(2, 100, 38, 166),
  ],
  [
    "front",
    BodySite.SideRightUpperAbdomen,
    BodySite.SideLeftUpperAbdomen,
    "M41 181 L51 181 L51 208 L37.5 208 Q40.5 194 41 181 Z",
    box(33, 168, 51, 208.5),
  ],
  [
    "front",
    BodySite.FrontRightUpperAbdomen,
    BodySite.FrontLeftUpperAbdomen,
    "M52 181 L80 181 L80 200 C75 200 71 204 71 208 L52 208 Z",
    box(51, 156, 80, 208.5),
  ],
  [
    "front",
    BodySite.SideRightLowerAbdomen,
    BodySite.SideLeftLowerAbdomen,
    "M37.5 209 L51 209 L51 233 L34 231 Q35 220 37.5 209 Z",
    box(29, 208.5, 51, 250),
  ],
  [
    "front",
    BodySite.FrontRightLowerAbdomen,
    BodySite.FrontLeftLowerAbdomen,
    "M52 209 L71 209 C71 214 75 218 80 218 L80 234 Q66 235 52 233 Z",
    box(51, 208.5, 80, 250),
  ],
  [
    "front",
    BodySite.FrontRightUpperThigh,
    BodySite.FrontLeftUpperThigh,
    "M38 264 Q50 261 65 267 L63 290 L35 290 Q34 272 38 264 Z",
    box(26, 254, 72, 290.5),
  ],
  [
    "front",
    BodySite.FrontRightLowerThigh,
    BodySite.FrontLeftLowerThigh,
    "M35 291 L63 291 Q62 306 59 317 Q50 321 40 318 Q36 306 35 291 Z",
    box(26, 290.5, 72, 332),
  ],
  [
    "back",
    BodySite.BackLeftUpperArm,
    BodySite.BackRightUpperArm,
    "M23 116 Q30 112 37 118 L36.5 128 L32 160 L19.5 160 Z",
    box(2, 104, 38, 170),
  ],
  [
    "back",
    BodySite.BackLeftLowerBack,
    BodySite.BackRightLowerBack,
    "M43 191 L73 194 L73 210 Q56 209 39.5 213 Q42 202 43 191 Z",
    box(32, 176, 76, 216),
  ],
  [
    "back",
    BodySite.BackLeftButtock,
    BodySite.BackRightButtock,
    "M40 222 Q58 217 76 222 L76 246 Q74 261 56 261 Q36 260 36 242 Q36 231 40 222 Z",
    box(28, 216, 80, 266),
  ],
  [
    "back",
    BodySite.SideLeftUpperThigh,
    BodySite.SideRightUpperThigh,
    "M33 282 L42 280 L42.5 306 L34.5 306 Q33 294 33 282 Z",
    box(8, 270, 56, 306.5),
  ],
  [
    "back",
    BodySite.SideLeftLowerThigh,
    BodySite.SideRightLowerThigh,
    "M34.5 307 L42.5 307 L44 331 L38 332 Q35.5 319 34.5 307 Z",
    box(8, 306.5, 56, 346),
  ],
];

const mirroredTouch = (touch: TouchArea): TouchArea => ({
  ...touch,
  x: FIGURE.width - touch.x - touch.width,
});

export const ZONE_SHAPES: readonly ZoneShape[] = SHAPES.flatMap(([view, left, right, d, touch]) => [
  { zone: left, view, d, touch, mirrored: false },
  { zone: right, view, d, touch: mirroredTouch(touch), mirrored: true },
]);

/** The box around a shape, in the picture. Every shape is given in absolute points. */
export function boundsOf({ d, mirrored }: Pick<ZoneShape, "d" | "mirrored">): TouchArea {
  const numbers = d
    .split(/[^\d.]+/)
    .filter(Boolean)
    .map(Number);
  const xs = numbers.filter((_, i) => i % 2 === 0);
  const ys = numbers.filter((_, i) => i % 2 === 1);
  const bounds = box(Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys));
  return mirrored ? mirroredTouch(bounds) : bounds;
}

/** The middle of the box around a shape, in the picture. */
export function centerOf(shape: Pick<ZoneShape, "d" | "mirrored">): [number, number] {
  const { x, y, width, height } = boundsOf(shape);
  return [x + width / 2, y + height / 2];
}

export function viewOf(zone: BodySite | null | undefined): BodyView | undefined {
  return ZONE_SHAPES.find((shape) => shape.zone === zone)?.view;
}
