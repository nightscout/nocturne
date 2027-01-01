<!-- The rhythm of the year: the golden hour, the best weekday, the typical day and the archetype. -->
<script lang="ts">
  import { typedPercent, wholePercent } from "#lib/utils/formatting.js";
  import {
    WrappedArchetype,
    WrappedSlideKind,
    type WrappedSlide,
    type WrappedStory,
  } from "@nocturne/api-client";
  import { plot, type Build } from "../engine/dot-field.svelte.js";
  import type { SlideEntry } from "../engine/story.js";
  import {
    DAY_SCATTER,
    SWARM,
    dayClock,
    dayScatter,
    level,
    ringRadius,
    weekdayOfIso,
    weekdaySwarm,
    yearScatter,
  } from "../formations/formations.js";
  import { TYPICAL, typicalDay } from "../formations/more-formations.js";
  import SlideBody from "./SlideBody.svelte";
  import { archetypeLine, archetypeName, traitText } from "./names.svelte.js";
  import {
    hourText,
    parseIsoDate,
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

  /** The golden hour as an arc on the rim of the 24-hour clock, in the 0..100 box. */
  function arc(hour: number) {
    const p = (a: number) =>
      `${(50 + Math.cos(a) * 52).toFixed(2)} ${(50 + Math.sin(a) * 52).toFixed(2)}`;
    const a0 = (hour / 24) * Math.PI * 2 - Math.PI / 2;
    const a1 = ((hour + 1) / 24) * Math.PI * 2 - Math.PI / 2;
    return `M${p(a0)} A52 52 0 0 1 ${p(a1)}`;
  }

  interface Shade {
    from: number;
    to: number;
    label: string;
  }

  /** The archetype's chart: every reading, the part that earned the name picked out. */
  function archetypeChart(id: WrappedArchetype | undefined): {
    build: Build;
    shade?: Shade;
    byDate: boolean;
  } {
    switch (id) {
      case WrappedArchetype.NightOwl:
        return {
          build: dayScatter((_, minute) => minute < 360),
          // @wc-include
          shade: {
            from: 0,
            to: 0.25,
            label: `${hourText(0, view.hour12)} to ${hourText(6, view.hour12)}`,
          },
          byDate: false,
        };
      case WrappedArchetype.EarlyBird:
        return {
          build: dayScatter((_, minute) => minute >= 360 && minute < 600),
          // @wc-include
          shade: {
            from: 0.25,
            to: 600 / 1440,
            label: `${hourText(6, view.hour12)} to ${hourText(10, view.hour12)}`,
          },
          byDate: false,
        };
      case WrappedArchetype.WeekendRider:
        return {
          build: dayScatter((day) => weekdayOfIso(view.days[day]?.date) >= 5),
          byDate: false,
        };
      case WrappedArchetype.Climber: {
        const total = Math.max(1, view.days.length);
        const from = Math.max(0, total - 90);
        return {
          build: yearScatter(from),
          shade: { from: from / total, to: 1, label: "Your last 90 days" },
          byDate: true,
        };
      }
      default:
        return { build: dayScatter(() => false), byDate: false };
    }
  }
</script>

{#if slide.kind === WrappedSlideKind.GoldenHour && slide.goldenHour}
  {@const hour = slide.goldenHour.hour ?? 0}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your golden hour is
      <em>{hourText(hour, view.hour12)} to {hourText(hour + 1, view.hour12)}</em>.
    </p>
    <div class="plot clock" data-square use:plot={{ slide: entry, build: dayClock(hour) }}>
      <svg viewBox="0 0 100 100" aria-hidden="true" class="wrapped-rise" style:--d="1500ms">
        <path d={arc(hour)} class="golden" />
        <circle cx="50" cy="50" r={ringRadius(view.range.low, 50)} class="band-ring" />
        <circle cx="50" cy="50" r={ringRadius(view.range.high, 50)} class="band-ring" />
        {#each [0, 6, 12, 18] as h (h)}
          {@const a = (h / 24) * Math.PI * 2 - Math.PI / 2}
          <text
            x={50 + Math.cos(a) * 55}
            y={50 + Math.sin(a) * 55 + 1.2}
            text-anchor="middle"
            class="tick"
          >
            {hourText(h, view.hour12)}
          </text>
        {/each}
      </svg>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      A sample of readings from across your year, by time of day. In this hour you were in range
      {wholePercent(slide.goldenHour.tirPercent ?? 0)} of the time, more than in any other waking
      hour.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Weekday && slide.weekday}
  {@const weekday = slide.weekday.weekday ?? 1}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      <em>{weekdayText(weekday)}</em> is your day.
    </p>
    <div class="plot swarm" use:plot={{ slide: entry, build: weekdaySwarm(view.days, weekday) }}>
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
        class="letters text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [1, 2, 3, 4, 5, 6, 7] as d (d)}
          <span class:best={d === weekday} data-card-labels={d === weekday ? "accent" : undefined}>
            {weekdayText(d, "short")}
          </span>
        {/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      Each dot is one day, placed by its time in range. On this day of the week you were in range
      {wholePercent(slide.weekday.tirPercent ?? 0)} of the time, more than on any other.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.TypicalDay && slide.typicalDay}
  {@const typical = slide.typicalDay}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your most typical day was <em>{weekdayDateText(parseIsoDate(typical.date))}</em>.
    </p>
    <div class="plot typical" use:plot={{ slide: entry, build: typicalDay(typical.trace ?? []) }}>
      <div
        class="band wrapped-rise top-(--top) bottom-(--bottom)"
        style:--d="1500ms"
        style:--top="{(1 - level(view.range.high, TYPICAL.lo, TYPICAL.hi)) * 100}%"
        style:--bottom="{level(view.range.low, TYPICAL.lo, TYPICAL.hi) * 100}%"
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
      The faint dots are a sample of readings from across your year, by time of day. The bright line
      is that one day. If your year were one day, it would look like this.
    </p>
  </SlideBody>
{:else if
  slide.kind === WrappedSlideKind.Archetype &&
  slide.archetype &&
  archetypeName(slide.archetype.archetype)
}
  {@const archetype = slide.archetype}
  {@const chart = archetypeChart(archetype.archetype)}
  <SlideBody class="pt-8.5">
    <p class="you wrapped-rise">You are</p>
    <h2 class="name wrapped-rise" style:--d="250ms">{archetypeName(archetype.archetype)}</h2>
    <p
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="500ms"
    >
      {archetypeLine(archetype.archetype)}
    </p>
    <div class="plot scatter" use:plot={{ slide: entry, build: chart.build }}>
      {#if chart.shade}
        <div
          class="shade wrapped-rise left-(--left) w-(--width)"
          style:--d="1500ms"
          style:--left="{chart.shade.from * 100}%"
          style:--width="{(chart.shade.to - chart.shade.from) * 100}%"
        >
          <span data-card-labels class="text-wrapped-caption font-medium text-(--story-ink)/64">
            {chart.shade.label}
          </span>
        </div>
      {/if}
      <div
        class="band wrapped-rise top-(--top) bottom-(--bottom)"
        style:--d="1500ms"
        style:--top="{(1 - level(view.range.high, DAY_SCATTER.lo, DAY_SCATTER.hi)) * 100}%"
        style:--bottom="{level(view.range.low, DAY_SCATTER.lo, DAY_SCATTER.hi) * 100}%"
      ></div>
      {#if !chart.byDate}
        <div
          data-card-labels
          class="hours text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
          style:--d="1500ms"
        >
          {#each [0, 6, 12, 18, 24] as hour (hour)}<span>{hourText(hour, view.hour12)}</span>{/each}
        </div>
      {/if}
    </div>
    <ul class="traits">
      {#each archetype.traits ?? [] as trait, i (trait.id)}
        <li class="wrapped-rise" style:--d="{1900 + i * 200}ms">{traitText(trait, view.hour12)}</li>
      {/each}
    </ul>
  </SlideBody>
{/if}

<style>
  .plot {
    position: relative;
    width: 100%;
  }
  /* Narrower than the slide, so the hour labels outside the ring stay on a phone's screen. */
  .clock {
    width: min(84%, 320px);
    aspect-ratio: 1;
    margin: 24px auto 16px;
  }
  .clock svg {
    position: absolute;
    inset: 0;
    width: 100%;
    height: 100%;
    overflow: visible;
  }
  .golden {
    fill: none;
    stroke: var(--drawn-gold);
    stroke-width: 1.6;
    stroke-linecap: round;
  }
  .band-ring {
    fill: none;
    stroke: color-mix(in oklab, var(--story-ink) 28%, transparent);
    stroke-width: 0.25;
    stroke-dasharray: 0.8 1.2;
  }
  .tick {
    font-size: 3.4px;
    fill: color-mix(in oklab, var(--story-ink) 60%, transparent);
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
    grid-template-columns: repeat(7, 1fr);
    text-align: center;
  }
  .letters .best {
    color: var(--chapter-accent);
    font-weight: 700;
  }
  .typical {
    height: 230px;
    margin: 34px 0 36px;
  }
  .you {
    margin: 0;
    font-family: var(--font-brand);
    font-weight: 220;
    font-size: 24px;
  }
  .name {
    margin: 2px 0 10px;
    font-family: var(--font-brand);
    font-weight: 700;
    font-size: 52px;
    line-height: 1;
    letter-spacing: -0.035em;
    color: var(--chapter-accent);
    text-wrap: balance;
  }
  .scatter {
    height: 200px;
    margin: 30px 0 36px;
  }
  .shade {
    position: absolute;
    top: -10px;
    bottom: 0;
    background: color-mix(in oklab, var(--chapter-accent) 9%, transparent);
    border-right: 1px dashed color-mix(in oklab, var(--chapter-accent) 50%, transparent);
  }
  .shade span {
    position: absolute;
    left: 4px;
    top: -16px;
    color: var(--chapter-accent);
    white-space: nowrap;
  }
  .band {
    position: absolute;
    left: 0;
    right: 0;
    border-top: 1px dashed color-mix(in oklab, var(--story-ink) 25%, transparent);
    border-bottom: 1px dashed color-mix(in oklab, var(--story-ink) 25%, transparent);
  }
  .hours {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -22px;
    display: flex;
    justify-content: space-between;
  }
  .traits {
    list-style: none;
    padding: 0;
    margin: 0;
    width: 100%;
    border-top: 1px solid color-mix(in oklab, var(--story-ink) 18%, transparent);
  }
  .traits li {
    padding: 8px 0;
    font-size: 15px;
    border-bottom: 1px solid color-mix(in oklab, var(--story-ink) 10%, transparent);
  }
  @media (max-height: 600px) {
    .name {
      font-size: 44px;
    }
  }
  @media (max-height: 560px) and (min-aspect-ratio: 4 / 3) {
    .you {
      font-size: 18px;
    }
    .name {
      margin-bottom: 6px;
      font-size: 34px;
    }
    .traits {
      margin-top: 8px;
    }
    .traits li {
      padding: 4px 0;
      font-size: 13px;
    }
  }
</style>
