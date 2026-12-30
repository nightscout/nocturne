<!-- The best moments: the best day, the longest run in range, the full days and the best month. -->
<script lang="ts">
  import { typedPercent, wholePercent } from "#lib/utils/formatting.js";
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import { countUp } from "../engine/count-up.js";
  import { plot, type Build } from "../engine/dot-field.svelte.js";
  import type { SlideEntry } from "../engine/story.js";
  import {
    SWARM,
    calendar,
    level,
    monthSwarm,
    trace,
    windowMonths,
  } from "../formations/formations.js";
  import { plural } from "#lib/utils/plural.js";
  import SlideBody from "./SlideBody.svelte";
  import IsoCalendar from "./IsoCalendar.svelte";
  import {
    clockText,
    dateOfDay,
    glucoseText,
    hourText,
    minuteOfDay,
    monthText,
    numberText,
    parseIsoDate,
    parseLocalDateTime,
    readingText,
    shortDayText,
    storyView,
    weekdayDateText,
    weekdayText,
  } from "./story-format.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
  }

  let { entry, story }: Props = $props();

  const slide = $derived(entry.slide);
  const view = $derived(storyView(story));

  const LO = 36;
  const HI = 252;
  /** Top of the plot to the value, in percent, on a trace's scale. */
  const top = (v: number, lo = LO, hi = HI) => (1 - level(v, lo, hi)) * 100;

  /** Once the skyline takes over, the dots go back to the sky. */
  let skyline = $state(false);
  const toSky: Build = ({ dots }) => dots.map(() => null);
</script>

{#if slide.kind === WrappedSlideKind.BestDay && slide.bestDay}
  {@const best = slide.bestDay}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your best day was <em>{weekdayDateText(parseIsoDate(best.date))}</em>.
    </p>
    <div
      class="plot day"
      use:plot={{ slide: entry, build: trace(best.trace ?? [], LO, HI, { size: 2 }) }}
    >
      <div
        class="band wrapped-rise top-(--top) bottom-(--bottom)"
        style:--d="1500ms"
        style:--top="{top(view.range.high)}%"
        style:--bottom="{100 - top(view.range.low)}%"
      ></div>
      <div
        class="mark wrapped-rise left-(--left) top-(--top)"
        style:--d="1900ms"
        style:--left="{((best.high?.minute ?? 0) / 1440) * 100}%"
        style:--top="{top(best.high?.mgdl ?? 0)}%"
      >
        <span class="call above">
          Highest {readingText(best.high, view.unit)},
          {clockText(best.high?.minute ?? 0, view.hour12)}
        </span>
      </div>
      <div
        class="mark wrapped-rise left-(--left) top-(--top)"
        style:--d="2100ms"
        style:--left="{((best.low?.minute ?? 0) / 1440) * 100}%"
        style:--top="{top(best.low?.mgdl ?? 0)}%"
      >
        <span class="call below">
          Lowest {readingText(best.low, view.unit)},
          {clockText(best.low?.minute ?? 0, view.hour12)}
        </span>
      </div>
      <div
        data-card-labels
        class="hours text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [0, 6, 12, 18, 24] as hour (hour)}<span>{hourText(hour, view.hour12)}</span>{/each}
      </div>
    </div>
    <div class="stamp wrapped-rise" style:--d="2300ms">
      <span class="text-wrapped-fig font-bold tabular-nums stamp-fig">
        {wholePercent(best.tirPercent ?? 0)}
      </span>
      <span class="stamp-words">
        in range, {glucoseText(view.range.low, view.unit)} to
        {glucoseText(view.range.high, view.unit)} {view.unitLabel}, from midnight to midnight
      </span>
    </div>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.LongestRun && slide.longestRun}
  {@const run = slide.longestRun}
  {@const values = run.trace ?? []}
  {@const spanDays = Math.max(1, Math.round(values.length / 288))}
  {@const last = Math.max(1, values.length - 1)}
  {@const start = parseLocalDateTime(run.start)}
  {@const end = parseLocalDateTime(run.end)}
  <SlideBody>
    <div class="run-fig wrapped-rise">
      <span
        class="text-wrapped-fig font-bold tabular-nums"
        use:countUp={{ to: run.hours ?? 0, ms: 2200, delay: 300 }}
      >
        {numberText(run.hours ?? 0)}
      </span>
      <span class="text-wrapped-unit font-semibold">hours</span>
    </div>
    <p
      class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise"
      style:--d="200ms"
    >
      in range with no break. Your longest run.
    </p>
    <div
      class="plot run"
      use:plot={{
        slide: entry,
        build: trace(values, LO, HI, {
          dim: (k) => k < (run.runFrom ?? 0) || k > (run.runTo ?? last),
          size: 1.5,
        }),
      }}
    >
      <div
        class="band wrapped-rise top-(--top) bottom-(--bottom)"
        style:--d="1500ms"
        style:--top="{top(view.range.high)}%"
        style:--bottom="{100 - top(view.range.low)}%"
      ></div>
      {#each Array.from({ length: spanDays }, (_, i) => i) as i (i)}
        <span
          data-card-labels
          class="day-label text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise left-(--left)"
          style:--d="1500ms"
          style:--left="{(i / spanDays) * 100}%"
        >
          {shortDayText(dateOfDay(view, (run.firstDay ?? 0) + i))}
        </span>
      {/each}
      <div
        class="bracket wrapped-rise left-(--left) right-(--right)"
        style:--d="2000ms"
        style:--left="{((run.runFrom ?? 0) / last) * 100}%"
        style:--right="{100 - ((run.runTo ?? last) / last) * 100}%"
      ></div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="2200ms"
    >
      From {weekdayText(((start.getDay() + 6) % 7) + 1)}
      {clockText(minuteOfDay(start), view.hour12)} to
      {weekdayText(((end.getDay() + 6) % 7) + 1)}
      {clockText(minuteOfDay(end), view.hour12)}, glucose stayed between
      {glucoseText(view.range.low, view.unit)} and {glucoseText(view.range.high, view.unit)}
      {view.unitLabel} all the time.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.FullDays && slide.fullDays}
  {@const count = slide.fullDays.count ?? 0}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      <em>{plural(count, ["# day", "# days"])}</em> stayed in range from start to end.
    </p>
    <div
      class="plot calendar"
      use:plot={{ slide: entry, build: skyline ? toSky : calendar(view.days) }}
    >
      <IsoCalendar days={view.days} onphase={(phase) => (skyline = phase >= 2)} />
    </div>
    <!-- What the drawing shows, for a screen reader, which the chart itself is hidden from. -->
    <p class="sr-only">
      Each column is one day of your year, a week to a row, as tall as its time in range. The bright
      ones never left
      {glucoseText(view.range.low, view.unit)} to {glucoseText(view.range.high, view.unit)}
      {view.unitLabel}.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.BestMonth && slide.bestMonth}
  {@const month = slide.bestMonth}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      <em>{monthText(month.month ?? 1)}</em> was your best month.
    </p>
    <div
      class="plot swarm"
      use:plot={{ slide: entry, build: monthSwarm(view.days, month.month ?? 1) }}
    >
      {#each [50, 75, 100] as p (p)}
        <div
          data-card-labels
          class="grid text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise top-(--top)"
          style:--d="1500ms"
          style:--top="{(1 - level(p, SWARM.lo, SWARM.hi)) * 100}%"
        >
          <span>{typedPercent(p)}</span>
        </div>
      {/each}
      <div
        data-card-labels
        class="letters letters-12 text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each windowMonths(view.days).map((w) => w.month) as m (m)}
          <span
            class:best={m === month.month}
            data-card-labels={m === month.month ? "accent" : undefined}
          >
            {monthText(m, "narrow")}
          </span>
        {/each}
      </div>
    </div>
    <div class="month-fig wrapped-rise" style:--d="1800ms">
      <span class="text-wrapped-fig font-bold tabular-nums">
        {wholePercent(month.tirPercent ?? 0)}
      </span>
      <span class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82">
        of the time in range, {glucoseText(view.range.low, view.unit)} to
        {glucoseText(view.range.high, view.unit)} {view.unitLabel}. Each dot is one day.
      </span>
    </div>
  </SlideBody>
{/if}

<style>
  .plot {
    position: relative;
    width: 100%;
  }
  .band {
    position: absolute;
    left: 0;
    right: 0;
    border-top: 1px dashed color-mix(in oklab, var(--glucose-in-range) 70%, white);
    border-bottom: 1px dashed color-mix(in oklab, var(--glucose-in-range) 70%, white);
    opacity: 0.55;
  }
  .day {
    height: 200px;
    margin: 54px 0 40px;
  }
  .mark {
    position: absolute;
    width: 0;
    height: 0;
  }
  .call {
    position: absolute;
    white-space: nowrap;
    font-size: 12px;
    font-weight: 600;
    /* As far to the left as its mark is across the chart, so it ends inside the chart at both ends. */
    transform: translateX(calc(-1 * var(--left)));
  }
  .call.above {
    bottom: 12px;
  }
  .call.below {
    top: 10px;
  }
  .hours {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -24px;
    display: flex;
    justify-content: space-between;
  }
  .stamp {
    display: flex;
    align-items: baseline;
    gap: 12px;
  }
  .stamp-fig {
    font-size: 56px;
  }
  .stamp-words {
    font-size: 15px;
    line-height: 1.35;
    color: color-mix(in oklab, var(--story-ink) 82%, transparent);
  }
  .run-fig {
    display: flex;
    align-items: baseline;
    gap: 10px;
  }
  .run {
    height: 170px;
    margin: 40px 0 28px;
  }
  .day-label {
    position: absolute;
    top: -22px;
    padding-left: 6px;
    white-space: nowrap;
    border-left: 1px solid color-mix(in oklab, var(--story-ink) 30%, transparent);
  }
  .bracket {
    position: absolute;
    bottom: -10px;
    height: 6px;
    border: 1px solid var(--chapter-accent);
    border-top: 0;
  }
  .calendar {
    height: 300px;
    margin: 18px 0 18px;
  }
  .swarm {
    height: 250px;
    margin: 30px 0 34px;
  }
  .grid {
    position: absolute;
    left: 0;
    right: 0;
    border-top: 1px solid color-mix(in oklab, var(--story-ink) 10%, transparent);
  }
  .grid span {
    position: absolute;
    left: 0;
    top: -15px;
  }
  .letters {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -22px;
    display: grid;
    text-align: center;
  }
  .letters-12 {
    grid-template-columns: repeat(12, 1fr);
  }
  .letters .best {
    color: var(--chapter-accent);
    font-weight: 700;
  }
  .month-fig {
    display: flex;
    flex-direction: column;
    gap: 6px;
  }
</style>
