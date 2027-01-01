<!-- The year in numbers: the readings ring, the kit, the choices, the loop and the shared work. -->
<script lang="ts">
  import { wholePercent } from "#lib/utils/formatting.js";
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import { countUp } from "../engine/count-up.js";
  import { plot } from "../engine/dot-field.svelte.js";
  import type { SlideEntry } from "../engine/story.js";
  import {
    windowMonths,
    ringRadius,
    sensors,
    wafflePer,
    waffles,
    yearRing,
  } from "../formations/formations.js";
  import { sharedWork } from "../formations/trivia-formations.js";
  import { plural } from "#lib/utils/plural.js";
  import SlideBody from "./SlideBody.svelte";
  import {
    dataSince,
    dayMonthText,
    glucoseText,
    hourText,
    monthText,
    numberText,
    storyView,
  } from "./story-format.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
  }

  let { entry, story }: Props = $props();

  const slide = $derived(entry.slide);
  const view = $derived(storyView(story));
  const yearDays = $derived(Math.max(1, view.days.length));
  const since = $derived(dataSince(view));
  const ticks = $derived(
    windowMonths(view.days)
      .filter((_, i) => i % 3 === 0)
      .map((m) => ({
        label: monthText(m.month, "short"),
        angle: (m.at / yearDays) * Math.PI * 2 - Math.PI / 2,
      }))
  );
</script>

{#if slide.kind === WrappedSlideKind.Readings && slide.readings}
  {@const count = slide.readings.count ?? 0}
  <SlideBody>
    {#if since}
      <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
        Your sensor kept count since {dayMonthText(since)}.
      </p>
    {:else}
      <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
        Your sensor kept count all year.
      </p>
    {/if}
    <div class="plot year-ring" data-square use:plot={{ slide: entry, build: yearRing(yearDays) }}>
      <svg viewBox="0 0 100 100" aria-hidden="true" class="wrapped-rise" style:--d="1400ms">
        <circle cx="50" cy="50" r={ringRadius(view.range.low, 50)} class="band-edge" />
        <circle cx="50" cy="50" r={ringRadius(view.range.high, 50)} class="band-edge" />
        {#each ticks as tick (tick.label)}
          <text
            x={50 + Math.cos(tick.angle) * 53.5}
            y={50 + Math.sin(tick.angle) * 53.5 + 1.2}
            text-anchor="middle"
            class="tick"
          >
            {tick.label}
          </text>
        {/each}
      </svg>
      <div class="year-centre">
        <span
          class="text-wrapped-fig font-bold tabular-nums year-count"
          use:countUp={{ to: count, ms: 2400, delay: 300 }}
        >
          {numberText(count)}
        </span>
        {#if since}
          <span class="text-wrapped-caption font-medium text-(--story-ink)/64">
            glucose readings since {dayMonthText(since)}
          </span>
        {:else}
          <span class="text-wrapped-caption font-medium text-(--story-ink)/64">
            glucose readings
          </span>
        {/if}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      The date goes around the ring. Higher glucose is further out. The two dashed rings are
      {glucoseText(view.range.low, view.unit)} and {glucoseText(view.range.high, view.unit)}
      {view.unitLabel}.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Kit && slide.kit}
  {@const kit = slide.kit}
  <SlideBody>
    {#if (kit.sites ?? 0) > 0}
      <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
        You changed <em>{plural(kit.sensors ?? 0, ["# sensor", "# sensors"])}</em> and
        <em>{plural(kit.sites ?? 0, ["# site", "# sites"])}</em>.
      </p>
    {:else}
      <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
        You changed <em>{plural(kit.sensors ?? 0, ["# sensor", "# sensors"])}</em>.
      </p>
    {/if}
    <div class="plot discs" use:plot={{ slide: entry, build: sensors(kit.sensors ?? 0) }}></div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1600ms"
    >
      Each circle is one sensor. Your readings fill them in the order of the year.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Decisions && slide.decisions}
  {@const doses = slide.decisions.doses ?? 0}
  {@const meals = slide.decisions.meals ?? 0}
  {@const per = wafflePer([doses, meals], 16, view.dotCount)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      You made a lot of choices this year.
    </p>
    <div
      class="plot waffles"
      use:plot={{
        slide: entry,
        build: waffles(
          [
            { n: Math.ceil(doses / per), c: "insulin" },
            { n: Math.ceil(meals / per), c: "carbs" },
          ],
          16
        ),
      }}
    ></div>
    <div class="columns">
      <div class="col">
        <span
          class="text-wrapped-fig font-bold tabular-nums col-fig"
          use:countUp={{ to: doses, ms: 1800, delay: 300 }}
        >
          {numberText(doses)}
        </span>
        <span class="col-label">insulin doses you gave</span>
      </div>
      <div class="col">
        <span
          class="text-wrapped-fig font-bold tabular-nums col-fig"
          use:countUp={{ to: meals, ms: 1800, delay: 700 }}
        >
          {numberText(meals)}
        </span>
        <span class="col-label">{plural(meals, ["meal you counted", "meals you counted"])}</span>
      </div>
    </div>
    <p
      data-card-note
      class="text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
      style:--d="1800ms"
    >
      {per === 1 ? "Each dot is one." : `Each dot is ${numberText(per)}.`}
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Loop && slide.loop}
  {@const changes = slide.loop.changes ?? 0}
  {@const unannounced = slide.loop.unannounced ?? 0}
  {@const per = wafflePer([changes], 30, view.dotCount)}
  <SlideBody>
    <span
      class="text-wrapped-fig font-bold tabular-nums wrapped-rise"
      use:countUp={{ to: changes, ms: 2200, delay: 200 }}
    >
      {numberText(changes)}
    </span>
    <p
      class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise loop-lead"
      style:--d="300ms"
    >
      {plural(changes, [
        "change your loop made, so you did not have to.",
        "changes your loop made, so you did not have to.",
      ])}
    </p>
    <div
      class="plot loop"
      use:plot={{ slide: entry, build: waffles([{ n: Math.ceil(changes / per), c: "basal" }], 30) }}
    ></div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      {per === 1
        ? "Each dot is one change to your insulin."
        : `Each dot is ${numberText(per)} changes to your insulin.`}
      {#if unannounced > 0}
        Your loop also took care of
        <strong>{plural(unannounced, ["# rise", "# rises"])}</strong> with no carbs entered.
      {/if}
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.SharedWork && slide.sharedWork}
  {@const work = slide.sharedWork}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      You and your loop <em>shared the work</em>.
    </p>
    <div
      class="plot shared"
      use:plot={{ slide: entry, build: sharedWork(work.hourlyLoopShare ?? []) }}
    >
      <div
        data-card-labels
        class="hours text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [0, 6, 12, 18, 24] as hour (hour)}<span>{hourText(hour, view.hour12)}</span>{/each}
      </div>
    </div>
    <div
      class="legend text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
      style:--d="1600ms"
    >
      <span><i class="key loop-key color-key"></i>Your loop</span>
      <span><i class="key you-key color-key"></i>You</span>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      At night, your loop gave <strong>{wholePercent(work.nightLoopPercent ?? 0)}</strong> of the
      insulin. In the day, you gave <strong>{wholePercent(work.dayYouPercent ?? 0)}</strong>.
    </p>
  </SlideBody>
{/if}

<style>
  .plot {
    position: relative;
    width: 100%;
  }
  .year-ring {
    width: min(100%, 330px);
    aspect-ratio: 1;
    margin: 20px auto 14px;
  }
  .year-ring svg {
    position: absolute;
    inset: 0;
    width: 100%;
    height: 100%;
    overflow: visible;
  }
  .band-edge {
    fill: none;
    stroke: color-mix(in oklab, var(--glucose-in-range) 70%, white);
    stroke-width: 0.25;
    stroke-dasharray: 0.8 1.2;
    opacity: 0.7;
  }
  .tick {
    font-size: 3.4px;
    fill: color-mix(in oklab, var(--story-ink) 70%, transparent);
  }
  .year-centre {
    position: absolute;
    inset: 0;
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    gap: 2px;
  }
  .year-count {
    font-size: 40px;
  }
  .discs {
    height: 300px;
    margin: 26px 0 18px;
  }
  .waffles {
    height: 220px;
    margin: 22px 0 8px;
  }
  .columns {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 22px;
    margin-bottom: 8px;
  }
  .col {
    display: flex;
    flex-direction: column;
    gap: 4px;
  }
  .col-fig {
    font-size: 44px;
  }
  .col-label {
    font-size: 15px;
    color: color-mix(in oklab, var(--story-ink) 80%, transparent);
  }
  .loop-lead {
    margin-top: 10px;
  }
  .loop {
    height: 220px;
    margin: 26px 0 20px;
  }
  .shared {
    height: 220px;
    margin: 30px 0 36px;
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
    width: 8px;
    height: 8px;
    border-radius: 50%;
  }
  .loop-key {
    background: var(--basal);
  }
  .you-key {
    background: var(--story-ink);
  }
  strong {
    font-weight: 700;
    color: var(--story-ink);
  }
  @media (max-height: 600px) {
    .year-count {
      font-size: 30px;
    }
  }
  @media (max-height: 560px) and (min-aspect-ratio: 4 / 3) {
    .year-count {
      font-size: min(32px, 7dvh);
    }
    .col-fig {
      font-size: 34px;
    }
  }
</style>
