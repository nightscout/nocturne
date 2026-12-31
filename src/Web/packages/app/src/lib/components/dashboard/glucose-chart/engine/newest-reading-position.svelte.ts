import { untrack } from "svelte";
import type { ChartDataView, GlucoseChartView } from "@nocturne/charts";
import type { ComponentProps } from "svelte";

type ToPixel = Parameters<NonNullable<ComponentProps<typeof GlucoseChartView>["onGlucosePlot"]>>[0];

/**
 * Where the chart draws the newest reading of its glucose line, in pixels from the card's top left.
 * `time` and `mgdl` name the reading, so a caller can tell it from one the chart does not draw yet:
 * a live reading of the running minute is drawn when the minute ends.
 */
export interface NewestReadingPosition {
  x: number;
  y: number;
  time: Date;
  /** The value the line is drawn at, which for a LOW or HIGH is its stand-in. */
  mgdl: number;
  /** The colour of its range on the chart. */
  color: string;
}

interface Options {
  view: Pick<ChartDataView, "glucoseData" | "displayDateRange" | "nowMinute">;
  /** Whether the first plot is complete. */
  ready: () => boolean;
  /** The time axis when not zoomed. */
  axis: () => { from: Date; to: Date };
  zoom: () => [Date, Date] | null;
  card: () => HTMLElement | undefined;
  plot: () => HTMLElement | undefined;
  /** What else in the card can move the plot without a change to its size. */
  above: () => HTMLElement | null;
  report: () => ((position: NewestReadingPosition | null) => void) | undefined;
  /** See {@link trackNewestReading}. */
  current: () => readonly number[] | undefined;
}

/** Whether the two are one reading. The page and the chart read it apart, so not to the millisecond. */
export const isReadingOf = (time: Date, mills: number) => Math.abs(time.getTime() - mills) < 1000;

const hundredths = (px: number) => Math.round(px * 100) / 100;

const sameAs = (a: NewestReadingPosition | null, b: NewestReadingPosition | null) =>
  a === b ||
  (a !== null &&
    b !== null &&
    a.x === b.x &&
    a.y === b.y &&
    a.mgdl === b.mgdl &&
    a.color === b.color &&
    a.time.getTime() === b.time.getTime());

/**
 * Reports the {@link NewestReadingPosition} each time it changes, and null when it goes: the chart
 * is not drawn or not shown, there is no reading, the reading is outside the time shown, or the
 * chart is of a period that ended before now. Hand `onGlucosePlot` to the chart. Call it during
 * component init.
 *
 * With two sensors the newest reading need not be the current one, so the first of the times in
 * `current` that the chart draws a reading of is the one reported.
 */
export function trackNewestReading(options: Options): {
  onGlucosePlot: (toPixel: ToPixel) => void;
} {
  let toPixel = $state.raw<ToPixel | null>(null);
  let moved = $state(0);
  let reported: NewestReadingPosition | null = null;
  let listener: ReturnType<Options["report"]>;

  const reading = $derived.by(() => {
    if (!options.ready() || options.view.displayDateRange.to.getTime() < options.view.nowMinute)
      return null;
    const axis = options.axis();
    // The server's readings can run past the end of the axis, which is the start of the minute.
    const drawn = options.view.glucoseData.filter(({ time }) => time <= axis.to);
    let newest = drawn.at(-1);
    for (const mills of options.current() ?? []) {
      const current = drawn.findLast(({ time }) => isReadingOf(time, mills));
      if (!current) continue;
      newest = current;
      break;
    }
    const [from, to] = options.zoom() ?? [axis.from, axis.to];
    return newest && newest.time >= from && newest.time <= to ? newest : null;
  });

  function locate(): NewestReadingPosition | null {
    const card = options.card();
    const plot = options.plot();
    if (!reading || !toPixel || !card || !plot) return null;
    const box = plot.getBoundingClientRect();
    if (box.width === 0 || box.height === 0) return null;
    const origin = card.getBoundingClientRect();
    const { x, y } = toPixel(reading.time, reading.sgv);
    return {
      x: hundredths(box.left - origin.left + x),
      y: hundredths(box.top - origin.top + y),
      time: reading.time,
      mgdl: reading.sgv,
      color: reading.color,
    };
  }

  function tell(position: NewestReadingPosition | null) {
    if (sameAs(position, reported)) return;
    reported = position;
    untrack(() => listener?.(position));
  }

  $effect(() => {
    const report = options.report();
    if (report !== listener) {
      tell(null);
      listener = report;
    }
    if (!listener) return;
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
    onGlucosePlot: (drawn) => (toPixel = drawn),
  };
}
