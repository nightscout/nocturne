<!-- The story at dusk: the year drawn in the chapter accent's dots, and the night's hours ahead. -->
<script lang="ts">
  import { CHAPTERS } from "./chapters.js";
  import { chapterTitle } from "./chapter-titles.svelte.js";
  import type { ChapterId } from "./chapter-ids.js";
  import { digits } from "./digits.js";
  import { plot } from "./dot-field.svelte.js";

  interface Props {
    year: number;
    /** The chapters this story runs through, in order (`storyChapters`). */
    chapters: readonly ChapterId[];
    /** The story's slides, which name some chapters (`chapterTitle`). */
    slides: readonly { kind?: string | null }[];
    /** The story entry the cover is, the key its formation registers under. */
    slide: object;
  }

  let { year, chapters, slides, slide }: Props = $props();

  const rows = $derived(
    chapters.map((id) => ({ id, clock: CHAPTERS[id].clock, title: chapterTitle(id, slides) }))
  );
</script>

<div class="cover">
  <h1>
    <span class="your wrapped-rise">Your</span>
    <span
      class="year"
      use:plot={{ slide, build: digits(String(year), { weight: 700, c: "accent" }) }}
    >
      <span class="sr-only">{year}</span>
    </span>
  </h1>
  <p class="sub wrapped-rise" style:--d="500ms">One night, from dusk to dawn. Stay up with us.</p>

  <ol class="tonight">
    {#each rows as row, i (row.id)}
      <li class="wrapped-rise" style:--d="{700 + i * 90}ms">
        <span class="hour">{row.clock}</span>
        <span>{row.title}</span>
      </li>
    {/each}
    <li class="wrapped-rise" style:--d="{700 + rows.length * 90}ms">
      <span class="hour">{CHAPTERS.Coda.clock}</span>
      <span>Sunrise: your card</span>
    </li>
  </ol>

  <p class="start wrapped-rise" style:--d="1700ms">Your story plays by itself.</p>
</div>

<style>
  .cover {
    position: absolute;
    inset: 0;
    padding: 28px 24px 0;
    display: flex;
    flex-direction: column;
  }
  h1 {
    margin: 0;
    line-height: 0.88;
  }
  .your {
    display: block;
    font-family: var(--font-brand);
    font-weight: 200;
    font-size: 64px;
    letter-spacing: -0.03em;
  }
  .year {
    display: block;
    position: relative;
    width: min(250px, 100%);
    height: 92px;
    margin-top: 4px;
  }
  .sub {
    margin: 16px 0 0;
    font-family: var(--font-brand);
    font-weight: 250;
    font-size: 22px;
    line-height: 1.2;
    max-width: 16em;
    text-wrap: balance;
  }
  .tonight {
    list-style: none;
    margin: 26px 0 0;
    padding: 0;
    border-top: 1px solid color-mix(in oklab, var(--story-ink) 22%, transparent);
  }
  .tonight li {
    display: grid;
    grid-template-columns: 58px minmax(0, 1fr);
    align-items: baseline;
    padding: 6px 0;
    border-bottom: 1px solid color-mix(in oklab, var(--story-ink) 11%, transparent);
    font-size: 15px;
  }
  .hour {
    font-size: 13px;
    color: color-mix(in oklab, var(--story-ink) 62%, transparent);
    font-variant-numeric: tabular-nums;
  }
  .start {
    margin: auto 0 24%;
    text-align: center;
    font-size: 14px;
    color: color-mix(in oklab, var(--story-ink) 82%, transparent);
  }
  /* Eleven rows and the title on a short phone. */
  @media (max-height: 700px) {
    .cover {
      padding-top: 14px;
    }
    .your {
      font-size: 48px;
    }
    .year {
      height: 76px;
    }
    .sub {
      margin-top: 10px;
      font-size: 19px;
    }
    .tonight {
      margin-top: 14px;
    }
    .tonight li {
      padding: 1px 0;
      font-size: 14px;
    }
    .start {
      margin-block: auto;
      padding-block: 6px;
    }
  }
  @media (max-height: 560px) and (min-aspect-ratio: 4 / 3) {
    .cover {
      display: grid;
      grid-template: auto auto 1fr / 1fr 1fr;
      column-gap: 40px;
      align-content: center;
      padding-top: 4px;
    }
    .your {
      font-size: 44px;
    }
    .year {
      height: 72px;
    }
    .sub {
      margin-top: 10px;
      font-size: 18px;
    }
    .tonight {
      grid-area: 1 / 2 / 4 / 3;
      align-self: center;
      margin: 0 0 10px;
      border-top: 0;
    }
    .tonight li {
      padding: 1px 0;
      font-size: 13px;
    }
    .hour {
      font-size: 12px;
    }
    .start {
      margin: 10px 0 0;
      padding: 0;
      text-align: left;
    }
  }
</style>
