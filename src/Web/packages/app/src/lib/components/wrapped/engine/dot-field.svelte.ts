// A slide marks the box its chart fills with `use:plot` and names the formation the story's dots
// take there; the dot field flies every dot to its new place.
import { untrack } from "svelte";
import { latestFor } from "./field.js";
import type { Paint } from "./paints.js";

/** One of the story's dots: a reading on day `day` of the window, `minute` past local midnight. */
export interface FieldDot {
  day: number;
  minute: number;
  mgdl: number;
}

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
  /** Draws the field over the slides rather than under them, for a chart on a card's own background. */
  over?: boolean;
}

export interface Registration extends PlotArgs {
  el: HTMLElement;
}

export class Registry {
  /**
   * The registrations every write starts from. Under async rendering, reading `regs` where a slide
   * that faded out lets go can give the value from before the next slide registered, and a write
   * made from that value drops the next slide's formation.
   */
  #list: Registration[] = [];
  regs = $state.raw<Registration[]>([]);

  #set(list: Registration[]) {
    this.#list = list;
    this.regs = list;
  }

  add(reg: Registration) {
    this.#set([...this.#list, reg]);
  }

  replace(old: Registration, next: Registration) {
    this.#set(this.#list.map((r) => (r === old ? next : r)));
  }

  remove(reg: Registration) {
    this.#set(this.#list.filter((r) => r !== reg));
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
    /**
     * Svelte calls this inside the effect that reads the action's argument, so the registry is read
     * and written untracked: tracked, the write would run that effect again, without end.
     */
    update(next: PlotArgs) {
      const updated = { el, ...next };
      untrack(() => target.replace(reg, updated));
      reg = updated;
    },
    destroy() {
      target.remove(reg);
    },
  };
}
