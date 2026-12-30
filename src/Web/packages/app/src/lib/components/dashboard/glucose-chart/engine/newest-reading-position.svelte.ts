import { untrack } from "svelte";
import type { ChartDataView, GlucoseChartView } from "@nocturne/charts";
import type { ComponentProps } from "svelte";

type ToPixel = Parameters<NonNullable<ComponentProps<typeof GlucoseChartView>["onGlucosePlot"]>>[0];

/**
 * Where the chart draws the newest reading of its glucose line, in pixels from the card's top left.
 * `time` and `mgdl` name the reading, so a caller can tell it from one the chart does not draw yet:
 * a reading of the running minute is drawn when the minute ends.
 */
export interface NewestReadingPosition {
  x: number;
  y: number;
  time: Date;
  /** The value the line is drawn at, which for a LOW or HIGH is its stand-in. */
  mgdl: number;
}

interface Options {
  view: Pick<ChartDataView, "glucoseData" | "displayDateRange" | "nowMinute">;
  /** The time the plot shows. */
  shown: () => { from: Date; to: Date };
  card: () => HTMLElement | undefined;
  plot: () => HTMLElement | undefined;
  /** What else in the card can move the plot without a change to its size. */
  above: () => HTMLElement | null;
  report: () => ((position: NewestReadingPosition | null) => void) | undefined;
}

const hundredths = (px: number) => Math.round(px * 100) / 100;

const sameAs = (a: NewestReadingPosition | null, b: NewestReadingPosition | null) =>
  a === b ||
  (a !== null &&
    b !== null &&
    a.x === b.x &&
    a.y === b.y &&
    a.mgdl === b.mgdl &&
    a.time.getTime() === b.time.getTime());

/**
 * Reports the {@link NewestReadingPosition} each time it changes, and null when it goes: the chart
 * is not drawn or not shown, there is no reading, the reading is outside the time shown, or the
 * chart is of a period that ended before now. Hand `onGlucosePlot` to the chart. Call it during
 * component init.
 */
export function trackNewestReading(options: Options): {
  onGlucosePlot: (toPixel: ToPixel) => void;
} {
  // With the plot it came from: a remounted plot has none until its own chart has measured itself.
  let drawn = $state.raw<{ toPixel: ToPixel; plot: HTMLElement | undefined } | null>(null);
  let moved = $state(0);
  let reported: NewestReadingPosition | null = null;

  const reading = $derived.by(() => {
    const newest = options.view.glucoseData.at(-1);
    if (!newest || options.view.displayDateRange.to.getTime() < options.view.nowMinute) return null;
    const { from, to } = options.shown();
    return newest.time >= from && newest.time <= to ? newest : null;
  });

  function locate(): NewestReadingPosition | null {
    const card = options.card();
    const plot = options.plot();
    if (!reading || !drawn || !card || !plot || drawn.plot !== plot) return null;
    const box = plot.getBoundingClientRect();
    if (box.width === 0 || box.height === 0) return null;
    const origin = card.getBoundingClientRect();
    const { x, y } = drawn.toPixel(reading.time, reading.sgv);
    return {
      x: hundredths(box.left - origin.left + x),
      y: hundredths(box.top - origin.top + y),
      time: reading.time,
      mgdl: reading.sgv,
    };
  }

  function tell(position: NewestReadingPosition | null) {
    if (sameAs(position, reported)) return;
    reported = position;
    untrack(() => options.report()?.(position));
  }

  $effect(() => {
    if (!options.report()) return;
    void moved;
    tell(locate());
  });

  $effect(() => {
    if (!options.report()) return;
    const observer = new ResizeObserver(() => (moved += 1));
    for (const element of [options.card(), options.plot(), options.above()])
      if (element) observer.observe(element);
    return () => observer.disconnect();
  });

  $effect(() => () => tell(null));

  return {
    onGlucosePlot: (toPixel) => (drawn = { toPixel, plot: untrack(options.plot) }),
  };
}
