<!-- Meals, from the carb entries: the steady ones, the pre-boluses and the walks after. -->
<script lang="ts">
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
    peakOf,
    walkCurves,
    walkScale,
  } from "../formations/formations.js";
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
  <div class="slide-body">
    <span class="fig rise" use:countUp={{ to: steady.count ?? 0, ms: 2000, delay: 200 }}>{numberText(steady.count ?? 0)}</span>
    <p class="lead rise" style:--d="200ms">meals stayed steady.</p>
    <div class="plot multiples" use:plot={{ slide: entry, build: mealGrid(curves) }}>
      {#each curves as _, i (i)}
        <div class="cell rise" style:--d="{1300 + i * 40}ms">
          <div
            class="cell-band"
            style:top="{10 + (1 - level(view.range.high, MEAL.lo, MEAL.hi)) * 80}%"
            style:bottom="{10 + level(view.range.low, MEAL.lo, MEAL.hi) * 80}%"
          ></div>
        </div>
      {/each}
    </div>
    <p class="body rise" style:--d="2000ms">
      That is {numberText(steady.percent ?? 0, 1)}% of your meals. Here are {curves.length} of them. For three hours after each
      one, glucose stayed between {glucoseText(view.range.low, view.unit)} and {glucoseText(view.range.high, view.unit)}
      {view.unitLabel}.
    </p>
  </div>
{:else if slide.kind === WrappedSlideKind.PreBolus && slide.preBolus}
  {@const pre = slide.preBolus}
  {@const typical = pre.typicalMinutes ?? 0}
  <div class="slide-body">
    <p class="lead rise">You gave a pre-bolus for <em>{numberText(pre.count ?? 0)} meals</em>.</p>
    <div class="plot bolus" use:plot={{ slide: entry, build: bolusTiming(pre.leadMinutes ?? []) }}>
      <div class="zero rise" style:--d="1400ms" style:left="100%"><span class="caption">Meal</span></div>
      <div class="typical rise" style:--d="1700ms" style:left="{bolusLeadX(typical) * 100}%">
        <span>{numberText(typical)} min</span>
      </div>
      <div class="axis caption rise" style:--d="1400ms">
        {#each [60, 45, 30, 15] as m (m)}
          <span style:left="{bolusLeadX(m) * 100}%">{m === BOLUS.max ? `${m}+ min` : `${m} min`}</span>
        {/each}
      </div>
    </div>
    <p class="body rise" style:--d="1900ms">
      Each dot is one meal, placed by the minutes before it that the insulin went in. Typically {numberText(typical)} minutes
      before you ate. That is {numberText(pre.percent ?? 0, 1)}% of the meals you gave insulin for.
    </p>
  </div>
{:else if slide.kind === WrappedSlideKind.Walks && slide.walks}
  {@const walks = slide.walks}
  {@const withWalk = walks.withWalk ?? []}
  {@const without = walks.without ?? []}
  {@const scale = walkScale(withWalk, without)}
  {@const at = (v: number) => (1 - level(v, scale.lo, scale.hi)) * 100}
  <div class="slide-body">
    <p class="lead rise">You went for a walk after <em>{numberText(walks.count ?? 0)} meals</em>.</p>
    <div class="plot walks" use:plot={{ slide: entry, build: walkCurves(withWalk, without) }}>
      <div class="gap rise" style:--d="1700ms" style:top="{at(peakOf(without))}%" style:bottom="{100 - at(peakOf(withWalk))}%">
        <span>{glucoseText(walks.smallerRiseMgdl ?? 0, view.unit)} {view.unitLabel} smaller</span>
      </div>
      <div class="hours caption rise" style:--d="1400ms"><span>Meal</span><span>1 h</span><span>2 h</span><span>3 h</span></div>
    </div>
    <div class="legend caption rise" style:--d="1500ms">
      <span><i class="key walked"></i>After a walk</span>
      <span><i class="key"></i>With no walk</span>
    </div>
    <p class="body rise" style:--d="1900ms">
      After a walk, the rise after your meal was {glucoseText(walks.smallerRiseMgdl ?? 0, view.unit)} {view.unitLabel} smaller.
    </p>
  </div>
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
  .gap {
    position: absolute;
    left: 40%;
    border-left: 1px solid var(--story-ink);
  }
  .gap span {
    position: absolute;
    left: 8px;
    top: 50%;
    transform: translateY(-50%);
    white-space: nowrap;
    font-size: 12px;
    font-weight: 600;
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
  }
</style>
