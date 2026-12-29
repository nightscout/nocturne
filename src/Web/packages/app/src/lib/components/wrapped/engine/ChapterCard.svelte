<!-- Opens a chapter: its hour drawn in the story's dots, and its title. -->
<script lang="ts">
  import { CHAPTERS } from "./chapters.js";
  import type { ChapterId } from "./chapter-ids.js";
  import { digits } from "./digits.js";
  import { plot } from "./dot-field.svelte.js";

  interface Props {
    chapter: ChapterId;
    /** The chapter's title in this story (`chapterTitle`). */
    title: string;
    /** The story entry this card is, the key its formation registers under. */
    slide: object;
  }

  let { chapter, title, slide }: Props = $props();

  const clock = $derived(CHAPTERS[chapter].clock);
</script>

<div class="card">
  <span class="hour" use:plot={{ slide, build: digits(clock, { weight: 300 }) }}>
    <span class="sr-only">{clock}</span>
  </span>
  <h2 class="title wrapped-rise" style:--d="700ms">{title}</h2>
</div>

<style>
  .card {
    position: absolute;
    inset: 0 24px;
    display: flex;
    flex-direction: column;
    justify-content: center;
    padding-bottom: 28%;
  }
  .hour {
    position: relative;
    display: block;
    width: 100%;
    height: 118px;
  }
  .title {
    position: relative;
    margin: 14px 0 0;
    font-family: var(--font-brand);
    font-weight: 600;
    font-size: 36px;
    line-height: 1.05;
    letter-spacing: -0.02em;
    text-wrap: balance;
  }
  @media (max-height: 560px) and (min-aspect-ratio: 4 / 3) {
    .card {
      padding-bottom: 5%;
    }
    .hour {
      height: 100px;
    }
  }
</style>
