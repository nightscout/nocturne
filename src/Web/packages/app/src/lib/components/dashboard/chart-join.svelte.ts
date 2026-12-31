import { untrack } from "svelte";
import type { Attachment } from "svelte/attachments";
import type { GlucoseFieldTone } from "#lib/utils/glucose-field-text.svelte.js";
import { isReadingStale } from "@nocturne/ui/glucose";
import {
  isReadingOf,
  type NewestReadingPosition,
} from "./glucose-chart/engine/newest-reading-position.svelte";

/** What the field of the current glucose shows, for the line that leaves it. */
export interface ShownOnField {
  tone: GlucoseFieldTone;
  /** When the reading on the field was taken; none without a reading. */
  mills: number | undefined;
}

const NOTHING: ShownOnField = { tone: "none", mills: undefined };

/**
 * What the current glucose field and the chart below it tell the line between them. The page makes
 * one, and each side writes its own part.
 */
export class ChartJoin {
  /** The field at its place in the page. */
  field = $state<HTMLElement>();
  /** How far the bar covers the chart card from its top, in pixels. */
  covered = $state(0);
  /** How much wider than the field the bar is, to the left. */
  grow = $state(0);
  shown = $state.raw(NOTHING);
  /** What the field showed for the reading before it. */
  private previous = $state.raw(NOTHING);
  /** The field that `shown` is from. */
  private owner: object | undefined;
  /** Where the chart draws the first of `times` that it draws, else its newest reading. */
  reading = $state.raw<NewestReadingPosition | null>(null);

  /**
   * The reading on the field, then the one before it, on which the line stays while the chart does
   * not draw the new one yet. One from before a pause is no place to wait.
   */
  readonly times = $derived(
    [this.shown, this.previous]
      .map(({ mills }) => mills)
      .filter((mills) => mills !== undefined)
      .filter((mills, _, [newest]) => !isReadingStale(mills, newest!))
  );

  /** What the field shows, or showed, for the reading that the line ends on. */
  readonly atReading = $derived(
    this.reading &&
      [this.shown, this.previous].find(
        ({ mills }) => mills !== undefined && isReadingOf(this.reading!.time, mills)
      )
  );

  /**
   * Told by a field, `owner`, on each change. A field that moves in the page is a new one, which
   * can be there before the old one has left.
   */
  show(shown: ShownOnField, owner: object) {
    const before = this.owner === owner ? untrack(() => this.shown) : NOTHING;
    if (this.owner !== owner || shown.mills !== before.mills) this.previous = before;
    this.owner = owner;
    this.shown = shown;
  }

  leave(owner: object) {
    if (this.owner !== owner) return;
    this.owner = undefined;
    this.shown = this.previous = NOTHING;
  }

  readonly attachField: Attachment<HTMLElement> = (element) => {
    this.field = element;
    return () => {
      if (this.field !== element) return;
      this.field = undefined;
      this.covered = this.grow = 0;
    };
  };
}
