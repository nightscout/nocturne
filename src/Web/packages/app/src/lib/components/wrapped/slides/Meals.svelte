<!-- Meals, from the carb entries: the steady ones, the pre-boluses and the walks after. -->
<script lang="ts">
  import { onePlacePercent } from "#lib/utils/formatting.js";
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import { countUp } from "../engine/count-up.js";
  import { plot } from "../engine/dot-field.svelte.js";
  import type { SlideEntry } from "../engine/story.js";
  import {
    BOLUS,
    MEAL,
    MEAL_GRID,
    bolusLeadX,
    bolusTiming,
    level,
    mealGrid,
    walkCurves,
  } from "../formations/formations.js";
  import SlideBody from "./SlideBody.svelte";
  import { minutesText } from "./names.svelte.js";
  import { glucoseText, numberText, storyView } from "./story-format.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
  }

  let { entry, story }: Props = $props();

  const slide = $derived(entry.slide);
  const view = $derived(storyView(story));
</script>

{#if slide.kind === WrappedSlideKind.SteadyMeals && slide.steadyMeals}
  {@const steady = slide.steadyMeals}
  {@const curves = (steady.curves ?? []).slice(0, MEAL_GRID.columns * MEAL_GRID.rows)}
  <SlideBody>
    <span
      class="text-wrapped-fig font-bold tabular-nums wrapped-rise"
      use:countUp={{ to: steady.count ?? 0, ms: 2000, delay: 200 }}
    >
      {numberText(steady.count ?? 0)}
    </span>
    <p
      class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise"
      style:--d="200ms"
    >
      meals stayed steady.
    </p>
    <div class="plot multiples" use:plot={{ slide: entry, build: mealGrid(curves) }}>
      {#each curves as _, i (i)}
        <div class="cell wrapped-rise" style:--d="{1300 + i * 40}ms">
          <div
            class="cell-band top-(--top) bottom-(--bottom)"
            style:--top="{10 + (1 - level(view.range.high, MEAL.lo, MEAL.hi)) * 80}%"
            style:--bottom="{10 + level(view.range.low, MEAL.lo, MEAL.hi) * 80}%"
          ></div>
        </div>
      {/each}
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="2000ms"
    >
      That is {onePlacePercent(steady.percent ?? 0)} of the meals with enough readings. Here are
      {curves.length} of them. For three hours after each one, glucose stayed between
      {glucoseText(view.range.low, view.unit)} and {glucoseText(view.range.high, view.unit)}
      {view.unitLabel}.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.PreBolus && slide.preBolus}
  {@const pre = slide.preBolus}
  {@const typical = pre.typicalMinutes ?? 0}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      You gave a pre-bolus for <em>{numberText(pre.count ?? 0)} meals</em>.
    </p>
    <div class="plot bolus" use:plot={{ slide: entry, build: bolusTiming(pre.leadMinutes ?? []) }}>
      <div class="zero wrapped-rise left-(--left)" style:--d="1400ms" style:--left="100%">
        <span data-card-labels class="text-wrapped-caption font-medium text-(--story-ink)/64">
          Meal
        </span>
      </div>
      <div
        class="typical wrapped-rise left-(--left)"
        style:--d="1700ms"
        style:--left="{bolusLeadX(typical) * 100}%"
      >
        <span>{minutesText(typical)}</span>
      </div>
      <div
        data-card-labels
        class="axis text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1400ms"
      >
        {#each [60, 45, 30, 15] as m (m)}
          <span class="left-(--left)" style:--left="{bolusLeadX(m) * 100}%">
            {minutesText(m, m === BOLUS.max)}
          </span>
        {/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1900ms"
    >
      Each dot is one meal, placed by the minutes before it that the insulin went in. Typically
      {numberText(typical)} minutes before you ate. That is {onePlacePercent(pre.percent ?? 0)} of
      the meals you gave insulin for.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Walks && slide.walks}
  {@const walks = slide.walks}
  {@const withWalk = walks.withWalk ?? []}
  {@const without = walks.without ?? []}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      You went for a walk after <em>{numberText(walks.count ?? 0)} meals</em>.
    </p>
    <div class="plot walks" use:plot={{ slide: entry, build: walkCurves(withWalk, without) }}>
      <div
        data-card-labels
        class="hours text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1400ms"
      >
        <span>Meal</span><span>1 h</span><span>2 h</span><span>3 h</span>
      </div>
    </div>
    <div
      class="legend text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
      style:--d="1500ms"
    >
      <span><i class="key walked color-key"></i>After a walk</span>
      <span><i class="key color-key"></i>With no walk</span>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1900ms"
    >
      After a walk, the rise after your meal was
      {glucoseText(walks.smallerRiseMgdl ?? 0, view.unit)} {view.unitLabel} smaller.
    </p>
  </SlideBody>
{/if}

<style>
  .plot {
    position: relative;
    width: 100%;
  }
  .multiples {
    height: 300px;
    margin: 24px 0 18px;
    display: grid;
    grid-template-columns: repeat(3, 1fr);
    grid-template-rows: repeat(4, 1fr);
  }
  .cell {
    position: relative;
  }
  .cell-band {
    position: absolute;
    left: 8%;
    right: 8%;
    background: color-mix(in oklab, var(--glucose-in-range) 14%, transparent);
    border-radius: 2px;
    @media (forced-colors: active) {
      border-block: 1px dashed;
    }
  }
  .bolus {
    height: 260px;
    margin: 34px 0 34px;
  }
  .zero {
    position: absolute;
    top: -14px;
    bottom: 0;
    border-left: 1px solid color-mix(in oklab, var(--carbs) 80%, transparent);
  }
  .zero span {
    position: absolute;
    top: -16px;
    left: -4px;
    transform: translateX(-50%);
    white-space: nowrap;
    color: var(--carbs);
  }
  .typical {
    position: absolute;
    top: 18%;
    width: 0;
  }
  .typical span {
    position: absolute;
    transform: translateX(-50%);
    white-space: nowrap;
    font-size: 13px;
    font-weight: 700;
    color: var(--insulin);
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
  .walks {
    height: 200px;
    margin: 34px 0 34px;
  }
  .hours {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -22px;
    display: flex;
    justify-content: space-between;
  }
  .legend {
    display: flex;
    gap: 18px;
    margin-bottom: 14px;
  }
  .legend span {
    display: inline-flex;
    align-items: center;
    gap: 6px;
  }
  .key {
    display: inline-block;
    width: 7px;
    height: 7px;
    border-radius: 50%;
    background: color-mix(in oklab, var(--story-ink) 50%, transparent);
  }
  .key.walked {
    background: var(--chapter-accent);
    @media (forced-colors: active) {
      background: color-mix(in srgb, var(--chapter-accent), CanvasText);
    }
  }
</style>
