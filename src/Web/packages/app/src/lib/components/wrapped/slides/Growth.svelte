<!-- Growth from the first 90 days to the last, and coming back from lows. -->
<script lang="ts">
  import { fixedPercent } from "#lib/utils/formatting.js";
  import {
    WrappedDirection,
    WrappedGrowthFigure,
    WrappedSlideKind,
    type WrappedSlide,
    type WrappedStory,
  } from "@nocturne/api-client";
  import { countUp } from "../engine/count-up.js";
  import { plot } from "../engine/dot-field.svelte.js";
  import type { SlideEntry } from "../engine/story.js";
  import { BACK, backX, recoveries } from "../formations/formations.js";
  import {
    growthDotsPerPoint,
    growthFocus,
    growthWaffle,
  } from "../formations/growth-formations.js";
  import SlideBody from "./SlideBody.svelte";
  import { growthFigureName, minutesText } from "./names.svelte.js";
  import { glucoseText, numberText, storyView } from "./story-format.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
  }

  let { entry, story }: Props = $props();

  const slide = $derived(entry.slide);
  const view = $derived(storyView(story));

  /** The waffle shows the first 90 days, then moves to the last 90. */
  let later = $state(false);
  $effect(() => {
    if (slide.kind !== WrappedSlideKind.Growth) return;
    const timer = setTimeout(() => (later = true), 2200);
    return () => clearTimeout(timer);
  });

  const figureText = (figure: WrappedGrowthFigure | undefined, value: number) =>
    fixedPercent(value, figure === WrappedGrowthFigure.Gmi ? 1 : 0);
</script>

{#if slide.kind === WrappedSlideKind.Growth && slide.growth}
  {@const growth = slide.growth}
  {@const from = growth.from ?? 0}
  {@const to = growth.to ?? 0}
  {@const focus = growthFocus(growth.figure)}
  {@const per = growthDotsPerPoint(growth.figure)}
  {@const build = growthWaffle(growth, later)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      {growthFigureName(growth.figure, view.unit)} went from
      <em>{figureText(growth.figure, from)}</em>
      to
      <em>{figureText(growth.figure, to)}</em>.
    </p>
    <div class="plot waffle" use:plot={{ slide: entry, build }}></div>
    <!-- A sighted reader sees what the dots are; the canvas tells a screen reader nothing. -->
    <p class="sr-only">
      {#if focus}
        Each dot is 1% of your time.
      {:else if per === 10}
        Each dot is 0.1%.
      {:else}
        Each dot is 1%.
      {/if}
    </p>
    {#if focus}
      <div class="state">
        {#key later}
          <span class="text-wrapped-fig font-bold tabular-nums state-fig wrapped-rise">
            {figureText(growth.figure, later ? to : from)}
          </span>
          <span
            class="state-label text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
          >
            {later ? "Last 90 days" : "First 90 days"}
          </span>
        {/key}
      </div>
      <p
        data-card-note
        class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
        style:--d="2600ms"
      >
        {growth.better === WrappedDirection.Up
          ? "More time where you want to be."
          : "Less time out of range."}
        You did that.
      </p>
    {:else}
      <div
        data-card-labels
        class="pair text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1600ms"
      >
        <span>First 90 days</span>
        <span>Last 90 days</span>
      </div>
      <p
        data-card-note
        class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
        style:--d="2600ms"
      >
        Lower is better, and you got it lower. You did that.
      </p>
    {/if}
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.ComingBack && slide.comingBack}
  {@const back = slide.comingBack}
  {@const median = back.medianMinutes ?? 0}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Lows happen. You came back from <em>{numberText(back.lows ?? 0)}</em> of them.
    </p>
    <div class="plot back" use:plot={{ slide: entry, build: recoveries(back.recoveries ?? []) }}>
      <div
        class="typical wrapped-rise left-(--left)"
        style:--d="2200ms"
        style:--left="{backX(median) * 100}%"
      >
        <span>{minutesText(median)}</span>
      </div>
      <div
        data-card-labels
        class="axis text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [0, 30, 60, 90] as m (m)}
          <span class="left-(--left)" style:--left="{backX(m) * 100}%">
            {minutesText(m, m === BACK.max)}
          </span>
        {/each}
      </div>
    </div>
    <p class="sr-only">Each dot is one low, placed by the minutes it took.</p>
    <div class="back-fig wrapped-rise" style:--d="2000ms">
      <span
        class="text-wrapped-fig font-bold tabular-nums"
        use:countUp={{ to: median, ms: 1400, delay: 2000 }}
      >
        {numberText(median)}
      </span>
      <span class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82">
        minutes, typically, from the start of a low to back above {glucoseText(70, view.unit)}
        {view.unitLabel}.
      </span>
    </div>
  </SlideBody>
{/if}

<style>
  .plot {
    position: relative;
    width: 100%;
  }
  .waffle {
    height: 260px;
    margin: 28px 0 14px;
  }
  .state {
    display: grid;
    justify-items: center;
    margin-bottom: 30px;
  }
  .state > * {
    grid-area: 1 / 1;
  }
  .state-label {
    align-self: end;
    transform: translateY(18px);
  }
  .state-fig {
    font-size: 56px;
    color: var(--chapter-accent);
  }
  .pair {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 8%;
    text-align: center;
    margin-bottom: 18px;
  }
  .back {
    height: 220px;
    margin: 34px 0 40px;
  }
  .typical {
    position: absolute;
    top: -10px;
    bottom: 0;
    border-left: 1px solid var(--chapter-accent);
  }
  .typical span {
    position: absolute;
    top: -16px;
    left: 6px;
    white-space: nowrap;
    font-size: 12px;
    font-weight: 700;
    color: var(--chapter-accent);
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
  .axis span:first-child {
    transform: none;
  }
  .axis span:last-child {
    transform: translateX(-100%);
  }
  .back-fig {
    display: flex;
    align-items: baseline;
    gap: 12px;
  }
  @media (max-height: 560px) and (min-aspect-ratio: 4 / 3) {
    /* The names of the two charts, under them. */
    .pair {
      position: absolute;
      inset: auto 24px 12px 53%;
      margin: 0;
    }
    .state {
      justify-items: start;
      margin: 14px 0 26px;
    }
    .back-fig {
      margin-top: 12px;
    }
  }
</style>
