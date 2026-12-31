<!-- Sunrise: the year's card, with the archetype and the story's headline numbers. -->
<script lang="ts">
  import { wholePercent } from "#lib/utils/formatting.js";
  import type { WrappedCodaPayload, WrappedSlide, WrappedStory } from "@nocturne/api-client";
  import type { Snippet } from "svelte";
  import CodaLayout from "../engine/CodaLayout.svelte";
  import { plot } from "../engine/dot-field.svelte.js";
  import type { SlideEntry } from "../engine/story.js";
  import { yearRing } from "../formations/formations.js";
  import { headlines } from "./headlines.svelte.js";
  import { archetypeName } from "./names.svelte.js";
  import { numberText, storyView } from "./story-format.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
    /** Buttons under the card, such as share. */
    actions?: Snippet;
  }

  let { entry, story, actions }: Props = $props();

  const coda: WrappedCodaPayload = $derived(entry.slide.coda ?? {});
  const view = $derived(storyView(story));
  const facts = $derived(headlines(coda.headlines ?? [], story));
</script>

<CodaLayout year={view.year} {actions}>
  <div
    class="card-ring"
    use:plot={{
      slide: entry,
      build: yearRing(Math.max(1, view.days.length), 1.5, true),
      over: true,
    }}
  ></div>
  {#if archetypeName(coda.archetype)}
    <div class="card-name">
      <span class="card-you">You are</span>
      <span class="card-archetype">{archetypeName(coda.archetype)}</span>
    </div>
  {/if}
  <dl class="card-facts">
    <div>
      <dt>Readings</dt>
      <dd>{numberText(coda.readings ?? 0)}</dd>
    </div>
    <div>
      <dt>Time in range</dt>
      <dd>{wholePercent(coda.tirPercent ?? 0)}</dd>
    </div>
    {#each facts as fact (fact.kind)}
      <div>
        <dt>{fact.label}</dt>
        <dd>{fact.value}</dd>
      </div>
    {/each}
  </dl>
</CodaLayout>

<style>
  /* The ring gives up its height before the facts under it are cut off; its dots fit the box it keeps. */
  .card-ring {
    position: relative;
    width: 76%;
    aspect-ratio: 1;
    flex: 0 1 auto;
    min-height: 0;
    margin: 6px auto 0;
  }
  .card-name {
    position: relative;
    margin-top: auto;
    display: flex;
    flex-direction: column;
  }
  .card-you {
    font-family: var(--font-brand);
    font-weight: 300;
    font-size: 15px;
  }
  .card-archetype {
    font-family: var(--font-brand);
    font-weight: 800;
    font-size: 30px;
    line-height: 0.95;
    letter-spacing: -0.035em;
    color: var(--chapter-accent);
  }
  .card-facts {
    position: relative;
    margin: 12px 0 0;
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 7px 10px;
    border-top: 1px solid color-mix(in oklab, var(--story-ink) 30%, transparent);
    padding-top: 9px;
  }
  .card-facts dt {
    font-size: 10px;
    font-weight: 600;
    color: color-mix(in oklab, var(--story-ink) 70%, transparent);
  }
  .card-facts dd {
    margin: 0;
    font-weight: 700;
    font-size: 16px;
    font-variant-numeric: tabular-nums;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  @media (max-height: 560px) and (min-aspect-ratio: 4 / 3) {
    .card-ring {
      position: absolute;
      inset: 0 auto 0 0;
      width: 36%;
      max-height: 100%;
      margin: auto 0;
    }
    .card-name,
    .card-facts {
      margin-left: 40%;
    }
    .card-name {
      margin-top: 0;
    }
    .card-archetype {
      font-size: 24px;
    }
    .card-facts {
      margin-top: 8px;
      gap: 3px 10px;
      padding-top: 6px;
    }
    .card-facts dd {
      font-size: 13px;
    }
  }
</style>
