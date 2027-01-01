<!-- Nights: the compression lows slept through, the best night, sleep and the loop's busiest night. -->
<script lang="ts">
  import { wholePercent } from "#lib/utils/formatting.js";
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import { countUp } from "../engine/count-up.js";
  import { plot } from "../engine/dot-field.svelte.js";
  import type { SlideEntry } from "../engine/story.js";
  import { level, litStars, trace } from "../formations/formations.js";
  import { HOURS, NIGHT, busyNight, hourColumns } from "../formations/more-formations.js";
  import SlideBody from "./SlideBody.svelte";
  import {
    glucoseText,
    hourText,
    numberText,
    parseIsoDate,
    storyView,
    weekdayDateText,
  } from "./story-format.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
  }

  let { entry, story }: Props = $props();

  const slide = $derived(entry.slide);
  const view = $derived(storyView(story));

  const LO = 36;
  const HI = 252;
  /** The night's axis, 22:00 to 07:00, as fractions of its width. */
  const NIGHT_TICKS = [
    { hour: 22, at: 0 },
    { hour: 2, at: 4 / 9 },
    { hour: 7, at: 1 },
  ];

  /** The sleep window as spans of the day, split where it crosses midnight. */
  function sleepSpans(from: number, to: number): { left: number; width: number }[] {
    if (from <= to) return [{ left: from / 1440, width: (to - from) / 1440 }];
    return [
      { left: 0, width: to / 1440 },
      { left: from / 1440, width: (1440 - from) / 1440 },
    ];
  }
</script>

{#snippet nightAxis()}
  <div
    data-card-labels
    class="night-axis text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
    style:--d="1500ms"
  >
    {#each NIGHT_TICKS as tick (tick.hour)}
      <span class="left-(--left)" style:--left="{tick.at * 100}%">
        {hourText(tick.hour, view.hour12)}
      </span>
    {/each}
  </div>
{/snippet}

{#if slide.kind === WrappedSlideKind.Compression && slide.compression}
  {@const count = slide.compression.count ?? 0}
  <SlideBody>
    <div
      class="pointer-events-none absolute inset-0"
      use:plot={{ slide: entry, build: litStars(count) }}
    ></div>
    <span
      class="text-wrapped-fig font-bold tabular-nums wrapped-rise"
      use:countUp={{ to: count, ms: 1800, delay: 200 }}
    >
      {numberText(count)}
    </span>
    <p
      class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise"
      style:--d="200ms"
    >
      {plural(count, [
        "time your sensor probably read low from pressure at night.",
        "times your sensor probably read low from pressure at night.",
      ])}
    </p>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise sky-note"
      style:--d="1400ms"
    >
      Each bright star is one of them. A sensor under you can read low when you are not.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.BestNight && slide.bestNight}
  {@const night = slide.bestNight}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your best night was <em>{weekdayDateText(parseIsoDate(night.date))}</em>.
    </p>
    <div
      class="plot night"
      use:plot={{ slide: entry, build: trace(night.trace ?? [], LO, HI, { size: 2.2 }) }}
    >
      <div
        class="band wrapped-rise top-(--top) bottom-(--bottom)"
        style:--d="1500ms"
        style:--top="{(1 - level(view.range.high, LO, HI)) * 100}%"
        style:--bottom="{level(view.range.low, LO, HI) * 100}%"
      ></div>
      {@render nightAxis()}
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1900ms"
    >
      From {hourText(22, view.hour12)} to {hourText(7, view.hour12)}, glucose was in range
      {wholePercent(night.tirPercent ?? 0)} of the time.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.SleptSteady && slide.sleptSteady}
  {@const sleep = slide.sleptSteady}
  {@const hour = sleep.hour ?? 0}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your steadiest hour of the year was one you <em>slept through</em>.
    </p>
    <div class="plot columns" use:plot={{ slide: entry, build: hourColumns(hour) }}>
      {#each sleepSpans(sleep.asleepFromMinute ?? 0, sleep.asleepToMinute ?? 0) as span, i (i)}
        <div
          class="sleep wrapped-rise left-(--left) w-(--width)"
          style:--d="1500ms"
          style:--left="{span.left * 100}%"
          style:--width="{span.width * 100}%"
        >
          {#if i === 0}
            <span
              data-card-labels="accent"
              class="text-wrapped-caption font-medium text-(--story-ink)/64"
            >
              Asleep, most nights
            </span>
          {/if}
        </div>
      {/each}
      <div
        class="band wrapped-rise top-(--top) bottom-(--bottom)"
        style:--d="1500ms"
        style:--top="{(1 - level(view.range.high, HOURS.lo, HOURS.hi)) * 100}%"
        style:--bottom="{level(view.range.low, HOURS.lo, HOURS.hi) * 100}%"
      ></div>
      <div
        data-card-labels
        class="hours text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [0, 6, 12, 18, 24] as h (h)}<span>{hourText(h, view.hour12)}</span>{/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      The calmest hour is
      {hourText(hour, view.hour12)} to {hourText(hour + 1, view.hour12)}, while you were asleep.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.BusyNight && slide.busyNight}
  {@const busy = slide.busyNight}
  {@const changes = busy.changes ?? []}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      On <em>{weekdayDateText(parseIsoDate(busy.date))}</em>, your loop worked all night.
    </p>
    <div class="plot busy" use:plot={{ slide: entry, build: busyNight(busy.trace ?? [], changes) }}>
      <div
        class="split wrapped-rise top-(--top)"
        style:--d="1500ms"
        style:--top="{NIGHT.changesTop * 100}%"
      >
        <span data-card-labels class="text-wrapped-caption font-medium text-(--story-ink)/64">
          {plural(changes.length, ["# change to your insulin", "# changes to your insulin"])}
        </span>
      </div>
      {@render nightAxis()}
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      It changed course <strong>{plural(changes.length, ["# time", "# times"])}</strong> overnight.
      You woke up at
      {glucoseText(busy.wakeMgdl ?? 0, view.unit)}
      {view.unitLabel}.
    </p>
  </SlideBody>
{/if}

<style>
  .sky-note {
    margin-top: 22px;
  }
  .plot {
    position: relative;
    width: 100%;
  }
  .night {
    height: 200px;
    margin: 40px 0 36px;
  }
  .band {
    position: absolute;
    left: 0;
    right: 0;
    border-top: 1px dashed color-mix(in oklab, var(--glucose-in-range) 70%, white);
    border-bottom: 1px dashed color-mix(in oklab, var(--glucose-in-range) 70%, white);
    opacity: 0.55;
  }
  .columns {
    height: 240px;
    margin: 40px 0 36px;
  }
  .sleep {
    position: absolute;
    top: -10px;
    bottom: 0;
    background: color-mix(in oklab, var(--chapter-accent) 9%, transparent);
    @media (forced-colors: active) {
      border-inline: 1px dashed;
    }
  }
  .sleep span {
    position: absolute;
    left: 4px;
    top: -16px;
    white-space: nowrap;
    color: var(--chapter-accent);
  }
  .busy {
    height: 240px;
    margin: 34px 0 36px;
  }
  .split {
    position: absolute;
    left: 0;
    right: 0;
    border-top: 1px solid color-mix(in oklab, var(--story-ink) 16%, transparent);
  }
  .split span {
    position: absolute;
    right: 0;
    top: -18px;
    color: var(--basal);
  }
  strong {
    font-weight: 700;
    color: var(--story-ink);
  }
  .hours {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -22px;
    display: flex;
    justify-content: space-between;
  }
  .night-axis {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -22px;
  }
  .night-axis span {
    position: absolute;
    transform: translateX(-50%);
    white-space: nowrap;
  }
  .night-axis span:first-child {
    transform: none;
  }
  .night-axis span:last-child {
    transform: translateX(-100%);
  }
</style>
