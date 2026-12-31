import type { Attachment } from "svelte/attachments";
import type { GlucoseFieldTone } from "#lib/utils/glucose-field-text.svelte.js";
import type { NewestReadingPosition } from "./glucose-chart/engine/newest-reading-position.svelte";

/** What the field of the current glucose shows, for the line that leaves it. */
export interface ShownOnField {
  tone: GlucoseFieldTone;
  /** When the reading on the field was taken; none without a reading. */
  mills: number | undefined;
}

/**
 * What the current glucose field and the chart below it tell the line between them. The page makes
 * one, and each side writes its own part.
 */
export class ChartJoin {
  /** The cell of the field. */
  field = $state<HTMLElement>();
  shown = $state.raw<ShownOnField>({ tone: "none", mills: undefined });
  /**
   * What the field last showed that the chart can have drawn: a reading of the running minute is
   * drawn when the minute ends, and until then the line stays on the one before it.
   */
  charted = $state.raw<ShownOnField>({ tone: "none", mills: undefined });
  /** Where the chart draws that reading, or else its newest, from its card's top left. */
  reading = $state.raw<NewestReadingPosition | null>(null);

  show(shown: ShownOnField, nowMinute: number) {
    this.shown = shown;
    if (shown.mills === undefined || shown.mills <= nowMinute) this.charted = shown;
  }

  readonly attachField: Attachment<HTMLElement> = (element) => {
    this.field = element;
    return () => {
      this.field = undefined;
    };
  };
}
