/** A normalised rectangle within the authored painting. */
export interface CropWindow {
  x: number;
  y: number;
  width: number;
  height: number;
}

export type ArtworkId =
  | 'wash'
  | 'crescent-moon'
  | 'alarm-bell'
  | 'linked-rings'
  | 'report-pages'
  | 'magnifying-glass'
  | 'confirmation-mark'
  | 'moonlit-shoreline'
  | 'distant-mountains'
  | 'connected-shores'
  | 'overlapping-shapes'
  | 'avatar-wash'
  | 'tab-underline'
  | 'selection-edge'
  | 'confirmation-background'
  | 'calendar'
  | 'clock'
  | 'stopwatch'
  | 'sunrise'
  | 'footprints'
  | 'apple'
  | 'pizza-slice'
  | 'spanner'
  | 'suitcase'
  | 'paint-palette'
  | 'key'
  | 'plug'
  | 'apartment'
  | 'world-globe'
  | 'github-mark'
  | 'heart'
  | 'blood-drop'
  | 'heart-rate'
  | 'shield'
  | 'people-group'
  | 'exclamation-mark'
  | 'chat-bubble'
  | 'phone'
  | 'cgm-sensor'
  | 'insulin-pump'
  | 'glucose-gauge'
  | 'ringing-bell'
  | 'hub-dawn-ridges';

export type PaletteId = 'moonlight' | 'water' | 'dusk' | 'ember' | 'moss' | 'slate';

/**
 * A Lucide icon element, shaped to match the vanilla `lucide` package's
 * `IconNode`: a `[tag, attrs]` pair in a 24x24 stroke-drawn icon. The host
 * app's `IconNode` (e.g. `import { Clock } from 'lucide'`) is assignable to
 * `IconNode[]` here, so no import from the peer is needed for the type.
 */
export type IconNode = readonly [tag: string, attrs: Record<string, string | number | undefined>];

/** The palette roles a scene's pigments can take, as the Rust `PigmentRole`. */
export type PigmentRole = 'base_wash' | 'shadow' | 'accent' | 'glow';

/**
 * Per-icon tuning layered over the ink-and-wash mapping (every Lucide stroke
 * as a brush line, then a loose pale underwash), keyed by Lucide name.
 * Every field is optional; an absent one keeps the library default.
 * Serialised camelCase straight onto the `iconScene` wire.
 */
export interface IconHints {
  /**
   * Indices of subpaths (flattened order) to tint: each is closed if open and
   * takes a stencilled second tint in `tintRole` under its line. Nothing is
   * filled unless named here or enclosed by a larger closed shape (see `tint`).
   */
  fill?: number[];
  /** Multiplier on the Lucide stroke half-width for the lines. 1.0 dries to about the Lucide weight. */
  markRadius?: number;
  /** Lines kept at `DetailLevel.Small` (longest first). Default: all of them. */
  smallMarks?: number;
  /** Circles lifted out of the wet underwash, in 24-grid units: `[cx, cy, r]`. */
  holes?: [number, number, number][];
  /** Pigment role of the underwash. Default `base_wash`. */
  bodyRole?: PigmentRole;
  /** Pigment role of the lines. Default `shadow`. */
  markRole?: PigmentRole;
  /** Pigment role of the second tint. Default `accent`. */
  tintRole?: PigmentRole;
  /** Whether the loose underwash is laid. Default `true`. */
  wash?: boolean;
  /** Multiplier on the underwash's size about the icon's centre. Default `1`. */
  washScale?: number;
  /** Whether small closed shapes enclosed by a larger one are tinted automatically. Default `true`. */
  tint?: boolean;
  /**
   * Lay the lines first and flood the wash over them once they are dry: the
   * icon is legible from the start of the reveal and the wash keeps settling
   * to its end. `false` lays the wash first and dries it before the lines;
   * much the same finished picture, but the sheet is dry soon after the last
   * line. Default `true`.
   */
  inkFirst?: boolean;
}

/**
 * An icon source for `Artwork`: the element list plus a name that becomes the
 * scene id (`lucide-<name>-<palette>-<seed>`). The host app supplies the
 * element list from `lucide` (e.g. `import { Clock } from 'lucide'`), whose
 * `IconNode` type matches this structurally. `hints` overrides the library's
 * built-in tuning per field.
 */
export interface IconArtworkSource {
  icon: IconNode[];
  name: string;
  hints?: IconHints;
}

export type ArtworkMode = 'auto' | 'live' | 'baked' | 'static';
export type ArtworkMotion = 'auto' | 'reduced' | 'full';
export type ArtworkQuality = 'auto' | 'low' | 'medium' | 'high';
export type ArtworkAutoplay = 'once' | 'never';

/**
 * How a component lays its canvas out in a container that is not the
 * artwork's own aspect. `contain` (default) sizes the canvas to the largest
 * box of the artwork's aspect that fits and centres it, leaving the
 * surrounding area transparent; `fill` stretches the artwork to the
 * container as the components did before aspect awareness.
 */
export type FitMode = 'contain' | 'fill';

/**
 * The page background the artwork sits on. `dark` keeps the palette and
 * switches the scene to luminous compositing (`Background::TransparentOnDark`).
 */
export type Surface = 'light' | 'dark';

/** How much of an artwork the catalogue draws for the size it is shown at. */
export type DetailLevel = 'small' | 'medium' | 'large' | 'extraLarge';

/** A scene-document operation, as the timeline's `op` field carries it. */
export type SceneOp = Record<string, unknown> | string;

/** An operation and the tick it lands on, counted from when it is handed over. */
export interface TimedOp {
  afterTicks: number;
  op: SceneOp;
}

/** The clock of a live session: see `ArtworkPlayer.paint`. */
export interface LiveClock {
  ticksPerSecond: number;
  /** Ticks the session keeps simulating after its last operation, then dries and stops. */
  idleTicks: number;
}

export interface ArtworkOptions {
  /** Default: the palette the artwork is baked in (`DEFAULT_PALETTE`), else moonlight. */
  palette?: PaletteId;
  /** Default: the engine's `DEFAULT_SEED`, which the baked assets are painted on, so live and baked show one picture. */
  seed?: number;
  /** 0..1, default 0.7: scales pigment concentration. */
  intensity?: number;
  /** Wall-clock length of the whole reveal, default 3000. */
  durationMs?: number;
  /**
   * 0..1, default 0.8: the share of the wall clock spent setting into the
   * page, after the brushwork finishes. `tail = 0.8` of a 3000 ms reveal
   * means 600 ms of brushwork then 2400 ms of settling. It used to mean a
   * share of simulation ticks, and for baked reveals a hold on the finished
   * frame; both are gone — the settle phase is now baked at wall-clock
   * spacing.
   */
  tail?: number;
  /**
   * Maps wall-clock progress (0..1) to the progress shown, e.g.
   * `import { cubicOut } from 'svelte/easing'`. Absent = the engine's
   * built-in front-loaded curve.
   */
  easing?: (t: number) => number;
  motion?: ArtworkMotion;
  quality?: ArtworkQuality;
  mode?: ArtworkMode;
  autoplay?: ArtworkAutoplay;
}

export const ARTWORK_IDS: readonly ArtworkId[] = [
  'wash',
  'crescent-moon',
  'alarm-bell',
  'linked-rings',
  'report-pages',
  'magnifying-glass',
  'confirmation-mark',
  'moonlit-shoreline',
  'distant-mountains',
  'connected-shores',
  'overlapping-shapes',
  'avatar-wash',
  'tab-underline',
  'selection-edge',
  'confirmation-background',
  'calendar',
  'clock',
  'stopwatch',
  'sunrise',
  'footprints',
  'apple',
  'pizza-slice',
  'spanner',
  'suitcase',
  'paint-palette',
  'key',
  'plug',
  'apartment',
  'world-globe',
  'github-mark',
  'heart',
  'blood-drop',
  'heart-rate',
  'shield',
  'people-group',
  'exclamation-mark',
  'chat-bubble',
  'phone',
  'cgm-sensor',
  'insulin-pump',
  'glucose-gauge',
  'ringing-bell',
  'hub-dawn-ridges',
];

export const PALETTE_IDS: readonly PaletteId[] = ['moonlight', 'water', 'dusk', 'ember', 'moss', 'slate'];

export const DEFAULT_INTENSITY = 0.7;
/** The detail the baked stills and strips are painted at (`scripts/bake-manifest.json`). */
export const BAKED_DETAIL: DetailLevel = 'large';
export const DEFAULT_DURATION_MS = 3000;
export const DEFAULT_TAIL = 0.8;

/**
 * How long a mark takes to arrive, in ms.
 *
 * This is a hover state on a UI element, not a hero: it has to feel like a
 * response to the pointer. The engine's own 3 s reveal is for a piece of
 * artwork someone is looking at, and reads as a hang on a card.
 */
export const DEFAULT_REVEAL_MS = 420;
/** The settle runs past the spread, so the mark is still gaining pigment when it stops moving. */
export const REVEAL_SETTLE_RATIO = 1.45;
/**
 * How long a state accent (`PaintedUnderline`, `SelectionEdge`) takes to paint
 * and dry, in ms. It answers a click, so like {@link DEFAULT_REVEAL_MS} it
 * cannot take a hero's 3 s: at that pace the underline's stroke took 300 ms to
 * cross the tab. Its paint phase is the first fifth.
 */
export const ACCENT_DURATION_MS = 1200;

/**
 * The natural width/height ratio of each catalogue artwork, from the baked
 * aspect table (icons and `wash` are square, scenes and accents keep the
 * ratio they were authored at). The components use it to size the canvas in
 * `contain` mode and to pick the detail tier from the actual painted box.
 */
export const ARTWORK_ASPECT: Readonly<Record<ArtworkId, number>> = {
  wash: 1,
  'crescent-moon': 1,
  'alarm-bell': 1,
  'linked-rings': 1,
  'report-pages': 1,
  'magnifying-glass': 1,
  'confirmation-mark': 1,
  'moonlit-shoreline': 16 / 9,
  'distant-mountains': 2,
  'connected-shores': 2,
  'overlapping-shapes': 1,
  'avatar-wash': 1,
  'tab-underline': 8,
  'selection-edge': 1 / 6,
  'confirmation-background': 3,
  'calendar': 1,
  'clock': 1,
  'stopwatch': 1,
  'sunrise': 1,
  'footprints': 1,
  'apple': 1,
  'pizza-slice': 1,
  'spanner': 1,
  'suitcase': 1,
  'paint-palette': 1,
  'key': 1,
  'plug': 1,
  'apartment': 1,
  'world-globe': 1,
  'github-mark': 1,
  'heart': 1,
  'blood-drop': 1,
  'heart-rate': 1,
  'shield': 1,
  'people-group': 1,
  'exclamation-mark': 1,
  'chat-bubble': 1,
  'phone': 1,
  'cgm-sensor': 1,
  'insulin-pump': 1,
  'glucose-gauge': 1,
  'ringing-bell': 1,
  'hub-dawn-ridges': 3,
};

export function artworkAspect(id: ArtworkId): number {
  return ARTWORK_ASPECT[id] ?? 1;
}

/**
 * Detail tier for the canvas's BACKING long edge (CSS size times device
 * pixel ratio, capped at 2). Mirrors `DetailLevel::detail_for_edge_px` in
 * the wasm crate: below 64 px small, below 192 px medium, below 320 px
 * large, 320 px and above extraLarge.
 */
export function detailForEdge(edgePx: number): DetailLevel {
  if (edgePx < 64) return 'small';
  if (edgePx < 192) return 'medium';
  if (edgePx < 320) return 'large';
  return 'extraLarge';
}

/** FNV-1a over the name, so the same person always receives the same wash. */
export function seedFromName(name: string): number {
  let h = 0x811c9dc5;
  for (let i = 0; i < name.length; i++) {
    h ^= name.charCodeAt(i);
    h = Math.imul(h, 0x01000193) >>> 0;
  }
  return h;
}
