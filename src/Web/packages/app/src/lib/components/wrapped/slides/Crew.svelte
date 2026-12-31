<!-- The crew who followed along, and the setup that did the work. -->
<script lang="ts">
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import { CREW_WASHES } from "../engine/paintings.js";
  import type { SlideEntry } from "../engine/story.js";
  import { plural } from "#lib/utils/plural.js";
  import { incidentalWatercolour } from "#lib/watercolour-deferral.svelte.js";
  import SlideBody from "./SlideBody.svelte";
  import { crewCount } from "./headlines.svelte.js";
  import { deviceKindLabel } from "./names.svelte.js";
  import {
    dayMonthText,
    dayMonthYearText,
    numberText,
    parseIsoDate,
    storyView,
  } from "./story-format.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
  }

  let { entry, story }: Props = $props();

  const art = incidentalWatercolour();
  const slide = $derived(entry.slide);
  const view = $derived(storyView(story));
</script>

{#if slide.kind === WrappedSlideKind.Crew && slide.crew}
  {@const crew = slide.crew}
  {@const people = crew.people ?? []}
  {@const total = crewCount(crew)}
  <SlideBody>
    <p class="font-brand text-wrapped-lead font-wrapped-lead text-balance wrapped-rise">
      <em>{plural(total, ["# person", "# people"])}</em> followed along this year.
    </p>
    {#if people.length > 0}
      <ul class="people" data-aside class:many={people.length > 4}>
        {#each people as person, i (i)}
          <li class="wrapped-bloom" style:--d="{400 + i * 200}ms">
            <span class="face" aria-hidden="true">
              {#if art.shown}
                <img
                  class="disc"
                  src={CREW_WASHES[i % CREW_WASHES.length]}
                  alt=""
                  decoding="async"
                />
              {/if}
              <span class="initial">{(person.name ?? "").slice(0, 1)}</span>
            </span>
            <span class="who">{person.name}</span>
          </li>
        {/each}
      </ul>
    {/if}
    {#if crew.hero?.name}
      <p
        class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise"
        style:--d="1800ms"
      >
        <strong>{crew.hero.name}</strong> answered {numberText(crew.hero.times ?? 0)} of your
        alerts, typically in {plural(crew.hero.medianSeconds ?? 0, ["# second", "# seconds"])}.
      </p>
    {/if}
    {#if (crew.alerts ?? 0) > 0}
      <p
        data-card-note
        class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise follow"
        style:--d="2200ms"
      >
        Your alerts got an answer {plural(crew.alerts ?? 0, ["# time", "# times"])}. You did not do
        this alone.
      </p>
    {:else}
      <p
        data-card-note
        class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise follow"
        style:--d="2200ms"
      >
        You did not do this alone.
      </p>
    {/if}
  </SlideBody>
{:else if slide.kind === WrappedSlideKind.Lineup && slide.lineup}
  {@const lineup = slide.lineup}
  {@const devices = lineup.devices ?? []}
  {@const headliner = devices[0]}
  <SlideBody class="items-center text-center pt-10">
    <p class="presents wrapped-rise">Your setup, {view.year}</p>
    {#if headliner}
      <h2 class="headliner wrapped-bloom" style:--d="300ms">{headliner.name}</h2>
      <p
        class="kind text-wrapped-caption font-medium text-(--story-ink)/64 wrapped-rise"
        style:--d="500ms"
      >
        {deviceKindLabel(headliner.kind)}
      </p>
    {/if}
    <ul class="acts" class:many={devices.length > 5} data-aside>
      {#each devices.slice(1) as device, i (i)}
        <li class="wrapped-rise" style:--d="{900 + i * 180}ms">
          <span>{device.name}</span>
          <span class="text-wrapped-caption font-medium text-(--story-ink)/64">
            {deviceKindLabel(device.kind)}
          </span>
        </li>
      {/each}
    </ul>
    {#if lineup.since}
      {@const since = parseIsoDate(lineup.since)}
      <p
        data-card-note
        class="max-w-[24em] text-wrapped-body text-pretty text-(--story-ink)/82 wrapped-rise since"
        style:--d="1900ms"
      >
        With Nocturne since
        {since.getFullYear() === view.year ? dayMonthText(since) : dayMonthYearText(since)}. Every
        reading and every dose in one place.
      </p>
    {/if}
  </SlideBody>
{/if}

<style>
  .people {
    list-style: none;
    padding: 0;
    margin: 30px 0 26px;
    display: grid;
    grid-template-columns: repeat(2, 1fr);
    gap: 20px 12px;
  }
  .people.many {
    grid-template-columns: repeat(4, 1fr);
    gap: 16px 8px;
  }
  .people li {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 8px;
    min-width: 0;
  }
  .face {
    position: relative;
    width: 72px;
    height: 72px;
    border-radius: 50%;
    overflow: hidden;
    display: grid;
    place-items: center;
  }
  .many .face {
    width: 56px;
    height: 56px;
  }
  .disc {
    position: absolute;
    inset: 0;
    width: 100%;
    height: 100%;
  }
  .initial {
    position: relative;
    font-family: var(--font-brand);
    font-weight: 600;
    font-size: 26px;
    color: var(--story-ink);
  }
  .who {
    max-width: 100%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-size: 15px;
    font-weight: 600;
  }
  strong {
    color: var(--chapter-accent);
    font-weight: 700;
  }
  .follow {
    margin-top: 10px;
  }
  .presents {
    margin: 0;
    font-family: var(--font-brand);
    font-weight: 250;
    font-size: 22px;
    color: color-mix(in oklab, var(--story-ink) 80%, transparent);
  }
  .headliner {
    margin: 14px 0 4px;
    font-family: var(--font-brand);
    font-weight: 800;
    font-size: 56px;
    line-height: 0.95;
    letter-spacing: -0.04em;
    color: var(--chapter-accent);
    text-wrap: balance;
    overflow-wrap: anywhere;
  }
  .kind {
    margin: 0 0 18px;
  }
  .acts {
    list-style: none;
    padding: 0;
    margin: 0;
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 6px;
  }
  .acts.many {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 10px 14px;
    align-items: start;
  }
  .acts.many li {
    font-size: 18px;
  }
  .acts li {
    display: flex;
    flex-direction: column;
    align-items: center;
    font-family: var(--font-brand);
    font-weight: 300;
    font-size: 24px;
    letter-spacing: -0.01em;
    line-height: 1.1;
  }
  .since {
    margin-top: 30px;
  }
  /* The page does not scroll, and eight devices under a name of three lines are higher than a low
     screen. A lineup of up to three devices has the room. */
  @media (max-height: 666px) {
    .headliner:where(:has(~ .acts > :nth-child(3))) {
      font-size: 40px;
    }
    .kind:where(:has(~ .acts > :nth-child(3))) {
      margin-bottom: 8px;
    }
    .acts.many li {
      font-size: 16px;
    }
    :where(.acts:has(> :nth-child(3))) ~ .since {
      margin-top: 14px;
    }
  }
  @media (max-height: 560px) and (min-aspect-ratio: 4 / 3) {
    .people,
    .acts {
      gap: 12px;
    }
    .headliner {
      margin-top: 8px;
      font-size: 40px;
    }
    .kind {
      margin-bottom: 0;
    }
    .acts li {
      font-size: 20px;
    }
    .acts.many li {
      font-size: 16px;
    }
    .since {
      margin-top: 14px;
    }
  }
</style>
