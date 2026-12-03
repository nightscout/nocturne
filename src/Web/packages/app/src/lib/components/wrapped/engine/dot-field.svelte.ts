// A slide marks the box its chart fills with `use:plot` and names the formation the story's dots
// take there; the dot field flies every dot to its new place.
import { latestFor, type Rgb } from "./field.js";

/** One of the story's dots: a reading on day `day` of the window, `minute` past local midnight. */
export interface FieldDot {
  day: number;
  minute: number;
  mgdl: number;
}

/**
 * A colour the field resolves from the theme: the glucose bands, the record kinds, the chapter
 * accent, white and gold.
 */
export type Paint =
  | "vlow"
  | "low"
  | "range"
  | "high"
  | "vhigh"
  | "insulin"
  | "carbs"
  | "basal"
  | "accent"
  | "white"
  | "gold";

/** The CSS custom property each paint reads, or a fixed colour. */
export const PAINT_SOURCES: Record<Paint, string | Rgb> = {
  vlow: "--glucose-very-low",
  low: "--glucose-low",
  range: "--glucose-in-range",
  high: "--glucose-high",
  vhigh: "--glucose-very-high",
  insulin: "--insulin",
  carbs: "--carbs",
  basal: "--basal",
  accent: "--chapter-accent",
  white: [248, 250, 252],
  gold: [255, 210, 120],
};

/** Where one dot goes, in px from the plot box's top left. */
export interface Target {
  x: number;
  y: number;
  r: number;
  c: Paint;
  a: number;
  /** 0..1: when this dot sets off, relative to the others. */
  o?: number;
}

export interface BuildContext {
  w: number;
  h: number;
  dots: readonly FieldDot[];
  /** Days in the story's window; a dot's `day` is below it. */
  days: number;
  /** The person's target range, mg/dL. */
  range: { low: number; high: number };
  /** Where dot `i` sits in the sky, in the same px space as the targets. */
  skyAt: (i: number) => { x: number; y: number };
}

/** A formation: a place for each dot, or null to send it back to the sky. */
export type Build = (ctx: BuildContext) => (Target | null)[];

export interface PlotArgs {
  /** The story entry the formation belongs to: the field draws the current entry's. */
  slide: object;
  build: Build;
}

export interface Registration extends PlotArgs {
  el: HTMLElement;
}

export class Registry {
  regs = $state.raw<Registration[]>([]);

  add(reg: Registration) {
    this.regs = [...this.regs, reg];
  }

  replace(old: Registration, next: Registration) {
    this.regs = this.regs.map((r) => (r === old ? next : r));
  }

  remove(reg: Registration) {
    this.regs = this.regs.filter((r) => r !== reg);
  }

  /** The formation for a slide. A slide that re-renders registers again before the old one goes. */
  for(slide: object): Registration | undefined {
    return latestFor(this.regs, slide);
  }
}

/** The one field's registry. Only actions write to it, so it is never touched on the server. */
export const registry = new Registry();

export function plot(el: HTMLElement, args: PlotArgs, target: Registry = registry) {
  let reg: Registration = { el, ...args };
  target.add(reg);
  return {
    update(next: PlotArgs) {
      const updated = { el, ...next };
      target.replace(reg, updated);
      reg = updated;
    },
    destroy() {
      target.remove(reg);
    },
  };
}
