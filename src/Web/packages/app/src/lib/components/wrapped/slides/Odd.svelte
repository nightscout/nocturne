<!-- Oddly specific: favourite numbers, the clock, habits and the year at scale. -->
<script lang="ts">
  import { typedPercent } from "#lib/utils/formatting.js";
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import { countUp } from "../engine/count-up.js";
  import { plot } from "../engine/dot-field.svelte.js";
  import type { SlideEntry } from "../engine/story.js";
  import { perDot, ringRadius, trace, windowMonths } from "../formations/formations.js";
  import { tower, towerTop, walkTrail, zoneYear } from "../formations/more-formations.js";
  import {
    BOLUS_SIZES,
    CARBS,
    amountHistogram,
    amountX,
    VESSEL,
    clockMatches,
    fillPercent,
    heartbeats,
    vessel,
    vesselFor,
  } from "../formations/odd-formations.js";
  import {
    columnWidth,
    countHistogram,
    countScale,
    fineX,
    ticksOn,
  } from "../formations/trivia-formations.js";
  import SlideBody from "./SlideBody.svelte";
  import { landmarkName, routeName, vesselName, zonePlace } from "./names.svelte.js";
  import {
    clockText,
    compactText,
    decimalText,
    glucoseText,
    hourText,
    isMgdl,
    monthText,
    numberText,
    parseIsoDate,
    shownText,
    shownToMgdl,
    storyView,
    towerText,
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

  /** The favourite histogram's axis, where the API's counts reach. */
  const FAVOURITE_TICKS = { mmol: [3.9, 6, 10, 14, 18], mgdl: [70, 100, 180, 250, 300] };

  /** The vessel's sides and bottom, just outside the box its dots fill. */
  const vesselPath = (() => {
    const l = VESSEL.left * 100 - 1.5;
    const r = VESSEL.right * 100 + 1.5;
    const t = VESSEL.top * 100;
    const b = VESSEL.bottom * 100 + 1.5;
    return `M ${l} ${t} L ${l} ${b - 4} Q ${l} ${b} ${l + 4} ${b} L ${r - 4} ${b} Q ${r} ${b} ${r} ${b - 4} L ${r} ${t}`;
  })();

  const quarterStarts = $derived(
    windowMonths(view.days)
      .filter((_, i) => i % 3 === 0)
      .map((m) => ({ label: monthText(m.month, "short"), at: m.at }))
  );
</script>

{#if slide.kind === WrappedSlideKind.Favourite && slide.favourite}
  {@const fav = slide.favourite}
  {@const scale = countScale(fav, mgdl ? 1 : 10, fav.value ?? 0)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your glucose's favorite number was
      <em>{shownText(fav.value ?? 0, view.unit)} {view.unitLabel}</em>.
    </p>
    <div
      class="plot hist"
      use:plot={{ slide: entry, build: countHistogram(scale, fav, toMgdl, [fav.value ?? 0]) }}
    >
      <div
        data-card-labels
        class="axis text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each ticksOn(scale, FAVOURITE_TICKS[mgdl ? "mgdl" : "mmol"]) as v (v)}
          <span class="left-(--left)" style:--left="{fineX(scale, v) * 100}%">
            {shownText(v, view.unit)}
          </span>
        {/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1700ms"
    >
      It came up <strong>{numberText(fav.times ?? 0)} times</strong>, more than any other number.
      {#if (scale.fold ?? 1) > 1}
        Each column is {shownText(columnWidth(scale), view.unit)} {view.unitLabel} wide, as tall as
        the count of readings in it. The bright column holds {shownText(fav.value ?? 0, view.unit)}.
      {:else}
        Each column is one value, as tall as the count of readings that showed it.
      {/if}
      The dots are a sample of your readings.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.ClockMatch && slide.clockMatch}
  {@const match = slide.clockMatch}
  {@const example = { minute: match.example?.minute ?? 0, value: match.example?.value ?? 0 }}
  {@const time = clockText(example.minute, mgdl)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your glucose matched the clock <em>{numberText(match.count ?? 0)} times</em>.
    </p>
    <div
      class="plot clock"
      use:plot={{
        slide: entry,
        build: clockMatches(match.matches ?? [], (v) => shownToMgdl(v, view.unit)),
      }}
    >
      <svg viewBox="0 0 100 100" aria-hidden="true" class="wrapped-rise" style:--d="1400ms">
        <circle cx="50" cy="50" r={ringRadius(view.range.low, 50)} class="band-ring" />
        {#each [0, 6, 12, 18] as h, i (h)}
          {@const a = (i / 4) * Math.PI * 2 - Math.PI / 2}
          <text
            x={50 + Math.cos(a) * 54}
            y={50 + Math.sin(a) * 54 + 1.2}
            text-anchor="middle"
            class="tick"
          >
            {hourText(h, view.hour12)}
          </text>
        {/each}
      </svg>
      <div class="centre wrapped-rise" style:--d="1700ms">
        <span class="match">{shownText(example.value, view.unit)}</span>
        <span data-card-labels class="text-wrapped-caption font-medium text-(--story-ink)/64">
          at {time}
        </span>
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1900ms"
    >
      {#if mgdl}
        Like {shownText(example.value, view.unit)} {view.unitLabel} at {time}: the same digits as
        the time.
      {:else}
        Like {shownText(example.value, view.unit)} {view.unitLabel} at {time}: the hour, then the
        tens of minutes.
      {/if}
      Each bright dot is one of them, at its time of day.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.FlattestHour && slide.flattestHour}
  {@const flat = slide.flattestHour}
  {@const startMinute = flat.startMinute ?? 0}
  {@const startIndex = Math.round(startMinute / 5)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your flattest hour:
      <em>
        {clockText(startMinute, view.hour12)} to {clockText((startMinute + 60) % 1440, view.hour12)}
      </em>
      on
      {weekdayDateText(parseIsoDate(flat.date))}.
    </p>
    <div
      class="plot flat"
      use:plot={{
        slide: entry,
        build: trace(flat.trace ?? [], 36, 252, {
          dim: (k) => k < startIndex || k >= startIndex + 12,
        }),
      }}
    >
      <div
        class="window wrapped-rise left-(--left) w-(--width)"
        style:--d="1500ms"
        style:--left="{(startIndex / 287) * 100}%"
        style:--width="{(12 / 287) * 100}%"
      ></div>
      <div
        data-card-labels
        class="hours text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [0, 12, 24] as hour (hour)}<span>{hourText(hour, view.hour12)}</span>{/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1700ms"
    >
      In that hour, your glucose moved only
      <strong>{glucoseText(flat.movedMgdl ?? 0, view.unit)} {view.unitLabel}</strong>. That is
      almost as flat as a sensor can see.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.CarbNumber && slide.carbNumber}
  {@const carbs = slide.carbNumber}
  {@const amounts = carbs.amounts ?? []}
  {@const total = carbs.total ?? 0}
  {@const per = perDot(total, Math.floor(view.dotCount * 0.9))}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your favorite carb number was <em>{numberText(carbs.grams ?? 0)} g</em>.
    </p>
    <div
      class="plot amounts"
      use:plot={{
        slide: entry,
        build: amountHistogram(amounts, total, CARBS, carbs.grams ?? 0, per, "carbs"),
      }}
    >
      <div
        data-card-labels
        class="axis text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [10, 30, 50, 75] as g (g)}
          <span class="left-(--left)" style:--left="{amountX(CARBS, g) * 100}%">{g} g</span>
        {/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1700ms"
    >
      You entered it <strong>{numberText(carbs.times ?? 0)} times</strong>.
      {per === 1
        ? "Each dot is one carb entry, stacked by size."
        : `Each dot is about ${numberText(per)} carb entries, stacked by size.`}
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.SignatureBolus && slide.signatureBolus}
  {@const dose = slide.signatureBolus}
  {@const sizes = dose.sizes ?? []}
  {@const total = dose.total ?? 0}
  {@const per = perDot(total, Math.floor(view.dotCount * 0.9))}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your signature dose was <em>{decimalText(dose.units ?? 0, 2)} units</em>.
    </p>
    <div
      class="plot amounts"
      use:plot={{
        slide: entry,
        build: amountHistogram(sizes, total, BOLUS_SIZES, dose.units ?? 0, per, "insulin"),
      }}
    >
      <div
        data-card-labels
        class="axis text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each [1, 2.5, 5, 7.5] as u (u)}
          <span class="left-(--left)" style:--left="{amountX(BOLUS_SIZES, u) * 100}%">
            {decimalText(u, 1)} U
          </span>
        {/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1700ms"
    >
      You gave it <strong>{numberText(dose.times ?? 0)} times</strong>, more than any other dose.
      {per === 1
        ? "Each dot is one dose you gave, stacked by size."
        : `Each dot is about ${numberText(per)} doses you gave, stacked by size.`}
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Teacup && slide.teacup}
  {@const cup = slide.teacup}
  {@const units = cup.units ?? 0}
  {@const ml = cup.millilitres ?? 0}
  {@const held = vesselFor(ml)}
  {@const percent = fillPercent(held.fill)}
  {@const name = vesselName(held.id)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      All year, your insulin came to <em>{numberText(ml, 1)} mL</em>.
    </p>
    <div class="plot cup" use:plot={{ slide: entry, build: vessel(held.fill) }}>
      <svg viewBox="0 0 100 100" aria-hidden="true" class="wrapped-rise" style:--d="1600ms">
        <path d={vesselPath} class="cup-line" />
      </svg>
      <span
        data-card-labels
        class="brim text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise top-(--top)"
        style:--d="1700ms"
        style:--top="{VESSEL.top * 100}%"
      >
        {name}, {numberText(held.ml)} mL
      </span>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      {#if ml > held.ml}
        That is more than {name} holds.
      {:else if percent >= 100}
        That fills {name}.
      {:else}
        That fills about {typedPercent(percent)} of {name}.
      {/if}
      It is <span use:countUp={{ to: units, ms: 1800, delay: 300 }}>{numberText(units)}</span> units
      of insulin.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Tower && slide.tower}
  {@const t = slide.tower}
  {@const metres = t.metres ?? 0}
  {@const landmarkMetres = t.landmarkMetres ?? 0}
  {@const top = towerTop(metres, landmarkMetres)}
  {@const landmark = landmarkName(t.landmark)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Stacked 1 mm each, your readings would stand <em>{towerText(metres)} m</em> tall.
    </p>
    <div class="plot tower" use:plot={{ slide: entry, build: tower(metres, top) }}>
      <div
        class="landmark wrapped-rise bottom-(--bottom)"
        style:--d="1600ms"
        style:--bottom="{(landmarkMetres / top) * 100}%"
      >
        <span>{landmark}, {towerText(landmarkMetres)} m</span>
      </div>
      <div
        class="top wrapped-rise bottom-(--bottom)"
        style:--d="1900ms"
        style:--bottom="{(metres / top) * 100}%"
      >
        <span>{towerText(metres)} m</span>
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="2100ms"
    >
      That is taller than {landmark}. All {numberText(t.readings ?? 0)} of them, one on top of the
      next.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Steps && slide.steps}
  {@const steps = slide.steps}
  {@const route = routeName(steps.route)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      You walked <em>{compactText(steps.total ?? 0)} steps</em> this year.
    </p>
    <div class="plot trail" use:plot={{ slide: entry, build: walkTrail(steps.daily ?? []) }}>
      {#if route.from && route.to}
        <span class="place from wrapped-rise" style:--d="1500ms">{route.from}</span>
        <span class="place to wrapped-rise" style:--d="1900ms">{route.to}</span>
      {/if}
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="2000ms"
    >
      That is about {numberText(steps.km ?? 0)} km, more than {route.phrase} ({numberText(
        steps.routeKm ?? 0
      )}
      km). Each dot is one day, placed by how far you walked to that day. Larger dots are days with
      more steps.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.TimeZones && slide.timeZones}
  {@const zones = slide.timeZones}
  {@const rows = (zones.zones ?? []).map((z) => z.zone ?? "")}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your glucose went to <em>{numberText(zones.count ?? rows.length)} time zones</em> with you.
    </p>
    <div
      class="plot zones"
      use:plot={{ slide: entry, build: zoneYear(rows, zones.home ?? "", zones.trips ?? []) }}
    >
      {#each rows as zone, i (zone)}
        <span
          data-card-labels
          class="zone text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise top-(--top)"
          style:--d="1500ms"
          style:--top="{((i + 0.5) / rows.length) * 100}%"
        >
          {zone === zones.home ? "Home" : zonePlace(zone)}
        </span>
      {/each}
      <div
        data-card-labels
        class="axis text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="1500ms"
      >
        {#each quarterStarts.filter((q) => q.at < view.days.length) as q (q.at)}
          <span
            class="left-(--left)"
            style:--left="{(q.at / Math.max(1, view.days.length)) * 100}%"
          >
            {q.label}
          </span>
        {/each}
      </div>
    </div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1800ms"
    >
      Each dot is a reading, in the time zone you were in that day. Your sensor kept up all the way.
    </p>
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Heartbeats && slide.heartbeats}
  {@const beats = slide.heartbeats}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      Your watch counted about <em>{compactText(beats.total ?? 0)} heartbeats</em> this year.
    </p>
    <div
      class="plot beats"
      use:plot={{ slide: entry, build: heartbeats(beats.perReading ?? 0) }}
    ></div>
    <p
      data-card-note
      class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
      style:--d="1700ms"
    >
      In the hours with heart rate data, that is about
      <strong>{numberText(beats.perReading ?? 0)} beats</strong> from one glucose reading to the
      next. Here they are.
    </p>
  </SlideBody>
{/if}

<style>
  .plot {
    position: relative;
    width: 100%;
  }
  .hist,
  .amounts {
    height: 280px;
    margin: 26px 0 34px;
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
  /* Narrower than the slide, so the hour labels outside the ring stay on a phone's screen. */
  .clock {
    width: min(84%, 320px);
    aspect-ratio: 1;
    margin: 22px auto 14px;
  }
  .clock svg,
  .cup svg {
    position: absolute;
    inset: 0;
    width: 100%;
    height: 100%;
    overflow: visible;
  }
  .band-ring {
    fill: none;
    stroke: color-mix(in oklab, var(--story-ink) 30%, transparent);
    stroke-width: 0.25;
    stroke-dasharray: 0.8 1.2;
  }
  .tick {
    font-size: 3.4px;
    fill: color-mix(in oklab, var(--story-ink) 60%, transparent);
  }
  .centre {
    position: absolute;
    inset: 0;
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
  }
  .match {
    font-weight: 700;
    font-size: 44px;
    color: var(--chapter-accent);
    letter-spacing: -0.03em;
  }
  .flat {
    height: 200px;
    margin: 30px 0 34px;
  }
  .window {
    position: absolute;
    top: -8px;
    bottom: -8px;
    border-left: 1px solid var(--chapter-accent);
    border-right: 1px solid var(--chapter-accent);
    background: color-mix(in oklab, var(--chapter-accent) 10%, transparent);
  }
  .hours {
    position: absolute;
    left: 0;
    right: 0;
    bottom: -22px;
    display: flex;
    justify-content: space-between;
  }
  .cup {
    width: min(100%, 300px);
    aspect-ratio: 1;
    margin: 18px auto 10px;
  }
  .brim {
    position: absolute;
    left: 0;
    right: 0;
    text-align: center;
    transform: translateY(-140%);
  }
  .cup-line {
    fill: none;
    stroke: color-mix(in oklab, var(--story-ink) 70%, transparent);
    stroke-width: 0.6;
    stroke-linejoin: round;
    stroke-linecap: round;
  }
  .beats {
    height: 250px;
    margin: 30px 0 22px;
  }
  .tower {
    height: 330px;
    margin: 22px 0 14px;
  }
  .landmark,
  .top {
    position: absolute;
    left: 0;
    right: 0;
    border-top: 1px dashed color-mix(in oklab, var(--story-ink) 45%, transparent);
  }
  .top {
    border-top-color: var(--chapter-accent);
  }
  .landmark span,
  .top span {
    position: absolute;
    right: 0;
    top: -17px;
    font-size: 12px;
    font-weight: 600;
  }
  .top span {
    left: 0;
    right: auto;
    color: var(--chapter-accent);
  }
  .trail {
    height: 270px;
    margin: 26px 0 18px;
  }
  .place {
    position: absolute;
    font-size: 13px;
    font-weight: 700;
  }
  .place.from {
    left: 0;
    bottom: -6px;
  }
  .place.to {
    right: 0;
    top: -6px;
    color: var(--chapter-accent);
  }
  .zones {
    height: 200px;
    margin: 30px 0 36px;
  }
  .zone {
    position: absolute;
    left: 0;
    transform: translateY(-140%);
  }
  strong {
    font-weight: 700;
    color: var(--story-ink);
  }
</style>
