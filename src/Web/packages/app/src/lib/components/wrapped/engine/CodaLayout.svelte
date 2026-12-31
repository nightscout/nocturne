<!--
  The frame of the story's last slide at sunrise: a story-size card with the year and the
  Nocturne mark, the card's contents, and the actions under it. The card itself never scales or
  moves in: its contents hold a plot box, which the dot field measures as it lays out.
-->
<script lang="ts">
  import type { Snippet } from "svelte";

  interface Props {
    year: number;
    /** The card's contents: its chart, the archetype, the facts. */
    children: Snippet;
    /** Buttons under the card, such as save and play again. */
    actions?: Snippet;
  }

  let { year, children, actions }: Props = $props();
</script>

<div class="coda">
  <article class="card" aria-label="Your {year} card">
    <div class="card-sky wrapped-bloom" aria-hidden="true"></div>
    <header class="card-head wrapped-rise" style:--d="300ms">
      <span class="card-year">{year}</span>
      <span class="card-mark">Nocturne</span>
    </header>
    <div class="card-body">
      {@render children()}
    </div>
  </article>

  {#if actions}
    <div
      class="actions wrapped-rise"
      style:--d="1400ms"
      role="group"
      aria-label="Card actions"
      data-story-controls
    >
      {@render actions()}
    </div>
  {/if}
</div>

<style>
  .coda {
    position: absolute;
    inset: 0;
    padding: 8px 24px 0;
    display: flex;
    flex-direction: column;
    align-items: center;
  }
  .card {
    position: relative;
    width: min(78%, 300px);
    aspect-ratio: 9 / 16;
    border-radius: 18px;
    overflow: hidden;
    display: flex;
    flex-direction: column;
    padding: 18px;
  }
  .card-sky {
    position: absolute;
    inset: 0;
    /* Dark enough under the white text to read against the dawn sky behind the card. */
    background: linear-gradient(
      to bottom,
      rgb(14 21 52 / 0.42) 0%,
      rgb(14 21 52 / 0.5) 52%,
      rgb(24 20 64 / 0.78) 100%
    );
    border: 1px solid color-mix(in oklab, var(--story-ink) 28%, transparent);
    border-radius: inherit;
  }
  .card-head {
    position: relative;
    display: flex;
    justify-content: space-between;
    align-items: baseline;
  }
  .card-year {
    font-family: var(--font-brand);
    font-weight: 700;
    font-size: 30px;
    letter-spacing: -0.03em;
  }
  .card-mark {
    font-family: var(--font-brand);
    font-weight: 700;
    font-size: 11px;
    letter-spacing: 0.24em;
    text-transform: uppercase;
    opacity: 0.8;
  }
  .card-body {
    position: relative;
    flex: 1;
    display: flex;
    flex-direction: column;
    min-height: 0;
  }
  .actions {
    display: flex;
    flex-wrap: wrap;
    justify-content: center;
    gap: 10px;
    margin-top: 18px;
  }
  @media (max-height: 560px) and (min-aspect-ratio: 4 / 3) {
    .coda {
      flex-direction: row;
      align-items: center;
      justify-content: center;
      gap: 24px;
      padding: 0 24px 14px;
    }
    .card {
      flex: 0 1 560px;
      width: auto;
      max-height: 340px;
      margin-block: auto;
      height: 100%;
      aspect-ratio: auto;
      padding: 12px 18px;
    }
    .card-year {
      font-size: 24px;
    }
    .actions {
      flex-direction: column;
      margin-top: 0;
    }
  }
</style>
