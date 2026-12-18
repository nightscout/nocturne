<!-- More oddly specific facts: values that never came up or came up in patterns, and the milestone. -->
<script lang="ts">
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import { countUp } from "../engine/count-up.js";
  import { digits } from "../engine/digits.js";
  import { plot } from "../engine/dot-field.svelte.js";
  import type { SlideEntry } from "../engine/story.js";
  import { level } from "../formations/formations.js";
  import {
    FIVE,
    NOON,
    countHistogram,
    dateMatch,
    fineX,
    fiveInARow,
    noonMidnight,
    columnWidth,
    countScale,
    valueScale,
    windowScale,
    ticksEvery,
    ticksOn,
  } from "../formations/trivia-formations.js";
  import { formatList } from "#lib/utils/formatting.js";
  import SlideBody from "./SlideBody.svelte";
  import {
    clockText,
    dateOfDay,
    dayMonthText,
    glucoseText,
    hourText,
    isMgdl,
    minuteOfDay,
    monthText,
    numberText,
    parseLocalDateTime,
    shownText,
    shownToMgdl,
    storyView,
    weekdayDateText,
  } from "./story-format.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
  }

  let { entry, story }: Props = $props();

  const slide = $derived(entry.slide);
  const view = $derived(storyView(story));
  const mgdl = $derived(isMgdl(view.unit));
  const toMgdl = $derived((v: number) => shownToMgdl(v, view.unit));

  /** The repeated-digits histogram's axis, where the API's counts reach. */
  const REPEAT_TICKS = { mmol: [4, 6, 8, 10], mgdl: [60, 100, 140, 180] };
</script>

{#if slide.kind === WrappedSlideKind.NeverSeen && slide.neverSeen}
  {@const never = slide.neverSeen}
  {@const all = valueScale(never, mgdl ? 1 : 10)}
  {@const value = never.value ?? 0}
  {@const scale = windowScale(never, mgdl ? 1 : 10, value)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      In range, your glucose hit every number <em>but one</em>.
    </p>
    <div class="plot hist" use:plot={{ slide: entry, build: countHistogram(scale, never, toMgdl) }}>
      <div
        class="gap wrapped-rise left-(--left)"
        style:--d="1600ms"
        style:--left="{fineX(scale, value) * 100}%"
      >
        <span data-card-labels class="text-wrapped-caption font-medium text-(--story-ink)/64"
          >{shownText(value, view.unit)}</span
        >
      </div>
      <div
        data-card-labels
        class="axis text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each ticksEvery(scale, mgdl ? 10 : 1).filter((v) => v !== value) as v (v)}<span
            class="left-(--left)"
            style:--left="{fineX(scale, v) * 100}%">{shownText(v, view.unit)}</span
          >{/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1900ms"
    >
      From {shownText(all.lo, view.unit)} to {shownText(all.hi, view.unit)}
      {view.unitLabel}, there are
      {numberText(never.of ?? 0)} values. You got {numberText(never.seen ?? 0)} of them.
      <strong>{shownText(value, view.unit)} {view.unitLabel}</strong> never came up. Each column is one
      value near it, as tall as the count of readings that showed it. The dots are a sample of your readings.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.DateMatch && slide.dateMatch}
  {@const match = slide.dateMatch}
  {@const example = dateOfDay(view, match.example?.day)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your glucose hit the date <em>{numberText(match.count ?? 0)} times</em>.
    </p>
    <div
      class="plot dates"
      use:plot={{ slide: entry, build: dateMatch(view.days, match.days ?? []) }}
    >
      <div
        data-card-labels
        class="date-ticks text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [1, 10, 20, 31] as d (d)}<span
            class="left-(--left)"
            style:--left="{((d - 0.5) / 31) * 100}%">{d}</span
          >{/each}
      </div>
      <div
        data-card-labels
        class="month-letters text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each Array.from({ length: 12 }, (_, i) => i + 1) as m (m)}<span
            >{monthText(m, "narrow")}</span
          >{/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      Like {shownText(match.example?.value ?? 0, view.unit)}
      {view.unitLabel} on {dayMonthText(example)}: day {example.getDate()}, month {example.getMonth() +
        1}. Each dot is one day of your year, a month to a row. The bright ones are the days it
      happened.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Milestone && slide.milestone}
  {@const milestone = slide.milestone}
  {@const at = parseLocalDateTime(milestone.at)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Reading number {numberText(milestone.nth ?? 0)} came at
      <em>{clockText(minuteOfDay(at), view.hour12)}</em>
      on
      {weekdayDateText(at)}.
    </p>
    <div
      class="plot figure"
      use:plot={{
        slide: entry,
        build: digits(numberText(milestone.nth ?? 0), { weight: 700, c: "accent" }),
      }}
    ></div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      It was <strong>{glucoseText(milestone.mgdl ?? 0, view.unit)} {view.unitLabel}</strong>.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.RepeatedDigits && slide.repeatedDigits}
  {@const repeated = slide.repeatedDigits}
  {@const scale = countScale(repeated, mgdl ? 1 : 10)}
  {@const values = repeated.values ?? []}
  {@const labels = (repeated.labels ?? []).filter((v) => v >= scale.lo && v <= scale.hi)}
  {@const times = repeated.times ?? 0}
  <SlideBody>
    {#if mgdl}
      <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
        Your glucose read the same both ways
        <em
          ><span use:countUp={{ to: times, ms: 1800, delay: 300 }}>{numberText(times)}</span> times</em
        >.
      </p>
    {:else}
      <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
        <em>{formatList(values.map((v) => shownText(v, view.unit)))} {view.unitLabel}</em> came up
        <span use:countUp={{ to: times, ms: 1800, delay: 300 }}>{numberText(times)}</span> times.
      </p>
    {/if}
    <div
      class="plot hist"
      use:plot={{
        slide: entry,
        build: countHistogram(scale, repeated, toMgdl, values, "readings"),
      }}
    >
      {#each labels as v (v)}
        <span
          data-card-labels
          class="lit-label text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise left-(--left)"
          style:--d="1600ms"
          style:--left="{fineX(scale, v) * 100}%">{shownText(v, view.unit)}</span
        >
      {/each}
      <div
        data-card-labels
        class="axis text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each ticksOn(scale, REPEAT_TICKS[mgdl ? "mgdl" : "mmol"]) as v (v)}<span
            class="left-(--left)"
            style:--left="{fineX(scale, v) * 100}%">{shownText(v, view.unit)}</span
          >{/each}
      </div>
    </div>
    {#if mgdl}
      <p
        data-card-note
        class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
        style:--d="1900ms"
      >
        Like {formatList(labels.slice(0, 2).map((v) => shownText(v, view.unit)))}.
        {#if (scale.fold ?? 1) > 1}
          Each column is {shownText(columnWidth(scale), view.unit)}
          {view.unitLabel} wide, as tall as the count of readings in it. The bright part of a column is
          the readings that read the same from each end.
        {:else}
          Each column is one value in {view.unitLabel}, as tall as the count of readings that showed
          it. The bright columns are the values that read the same from each end.
        {/if}
      </p>
    {:else}
      <p
        data-card-note
        class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
        style:--d="1900ms"
      >
        {#if (scale.fold ?? 1) > 1}
          Each column is {shownText(columnWidth(scale), view.unit)}
          {view.unitLabel} wide, as tall as the count of readings in it. The bright part of a column is
          the readings with the same digit two times.
        {:else}
          Each column is one value in {view.unitLabel}, as tall as the count of readings that showed
          it. The bright columns are the values with the same digit two times.
        {/if}
      </p>
    {/if}
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.FiveInARow && slide.fiveInARow}
  {@const five = slide.fiveInARow}
  {@const example = five.example}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Five readings in a row, all the same. <em>{numberText(five.count ?? 0)} times</em>.
    </p>
    <div
      class="plot dashes"
      use:plot={{ slide: entry, build: fiveInARow(five.runs ?? [], toMgdl) }}
    >
      <div
        class="band wrapped-rise top-(--top) bottom-(--bottom)"
        style:--d="1500ms"
        style:--top="{(1 - level(view.range.high, FIVE.lo, FIVE.hi)) * 100}%"
        style:--bottom="{level(view.range.low, FIVE.lo, FIVE.hi) * 100}%"
      ></div>
      <div
        data-card-labels
        class="hours text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [0, 6, 12, 18, 24] as hour (hour)}<span>{hourText(hour, view.hour12)}</span>{/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      Each bright dash is a run of readings with no change, at its time of day.
      {#if example}
        The longest: {numberText(example.length ?? 0)} readings at {shownText(
          example.value ?? 0,
          view.unit
        )}
        {view.unitLabel}, from
        {clockText(example.minute ?? 0, view.hour12)} on {weekdayDateText(
          dateOfDay(view, example.day)
        )}.
      {/if}
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.NoonMidnight && slide.noonMidnight}
  {@const noon = slide.noonMidnight}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      On <em>{numberText(noon.count ?? 0)} days</em>, noon matched midnight.
    </p>
    <div
      class="plot square"
      use:plot={{ slide: entry, build: noonMidnight(noon.pairs ?? [], noon.matchedDays ?? []) }}
    >
      <svg
        viewBox="0 0 100 100"
        preserveAspectRatio="none"
        aria-hidden="true"
        class="wrapped-rise"
        style:--d="1500ms"
      >
        <line x1="0" y1="100" x2="100" y2="0" class="diagonal" />
      </svg>
      <span
        data-card-labels
        class="x-label text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        At {hourText(0, view.hour12)}, {glucoseText(NOON.lo, view.unit)} to {glucoseText(
          NOON.hi,
          view.unit
        )}
        {view.unitLabel}
      </span>
      <span
        class="y-label text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms">At {hourText(12, view.hour12)}</span
      >
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      Each dot is one day, placed by its readings at midnight and at noon. On the bright ones, the
      two were the same.
    </p>
  </SlideBody>
{/if}

<style>
  .plot {
    position: relative;
    width: 100%;
  }
  .hist {
    height: 230px;
    margin: 40px 0 44px;
  }
  .axis {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -22px;
  }
  .axis span {
    position: absolute;
    transform: translateX(-50%);
    white-space: nowrap;
  }
  .gap {
    position: absolute;
    top: 18%;
    bottom: 0;
    width: 0;
    border-left: 1px dashed var(--chapter-accent);
  }
  .gap span {
    position: absolute;
    top: -18px;
    transform: translateX(-50%);
    color: var(--chapter-accent);
    font-weight: 700;
  }
  .lit-label {
    position: absolute;
    top: -20px;
    transform: translateX(-50%);
    color: var(--chapter-accent);
    font-weight: 700;
  }
  .dates {
    width: 310px;
    max-width: calc(100% - 16px);
    height: 120px;
    margin: 34px auto 24px;
  }
  .date-ticks {
    position: absolute;
    left: 0;
    right: 0;
    top: -20px;
  }
  .date-ticks span {
    position: absolute;
    transform: translateX(-50%);
  }
  .month-letters {
    position: absolute;
    left: -16px;
    top: 0;
    bottom: 0;
    display: grid;
    grid-template-rows: repeat(12, 1fr);
    align-items: center;
    font-size: 9px;
    line-height: 1;
  }
  .figure {
    height: 120px;
    margin: 40px 0 28px;
  }
  .dashes {
    height: 220px;
    margin: 34px 0 36px;
  }
  .band {
    position: absolute;
    left: 0;
    right: 0;
    border-top: 1px dashed color-mix(in oklab, var(--glucose-in-range) 70%, white);
    border-bottom: 1px dashed color-mix(in oklab, var(--glucose-in-range) 70%, white);
    opacity: 0.55;
  }
  .hours {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -22px;
    display: flex;
    justify-content: space-between;
  }
  strong {
    font-weight: 700;
    color: var(--story-ink);
  }
  .square {
    width: min(100%, 280px);
    aspect-ratio: 1;
    margin: 30px auto 36px;
  }
  .square svg {
    position: absolute;
    inset: 0;
    width: 100%;
    height: 100%;
    overflow: visible;
  }
  .diagonal {
    stroke: color-mix(in oklab, var(--chapter-accent) 60%, transparent);
    stroke-width: 0.5;
    stroke-dasharray: 1.5 1.5;
    vector-effect: non-scaling-stroke;
  }
  .x-label {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -22px;
    text-align: center;
  }
  .y-label {
    position: absolute;
    left: -8px;
    top: 50%;
    transform: translateX(-50%) rotate(-90deg);
    white-space: nowrap;
  }
</style>
