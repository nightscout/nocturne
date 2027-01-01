<script lang="ts">
  import { untrack, type Snippet } from "svelte";
  import TrendArrow from "@nocturne/ui/ui/trend-arrow.svelte";
  import { directionArrowCount } from "@nocturne/ui/glucose";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import WifiOff from "@lucide/svelte/icons/wifi-off";
  import type { GlucoseFieldText, GlucoseFieldTone } from "#lib/utils/glucose-field-text.svelte.js";

  interface Props {
    text: GlucoseFieldText;
    /**
     * What a screen reader speaks, politely, when it changes. Without the age, which would speak
     * the reading again each minute.
     */
    announcement: string;
    /** A control in the top corner below the `md` width, where the field has a row for it. */
    leading?: Snippet;
    class?: string;
  }

  const { text, announcement, leading, class: className }: Props = $props();

  const tones: Record<GlucoseFieldTone, string> = {
    "very-low": "bg-glucose-field-very-low text-glucose-field-very-low-foreground",
    low: "bg-glucose-field-low text-glucose-field-low-foreground",
    "in-range": "bg-glucose-field-in-range text-glucose-field-in-range-foreground",
    high: "bg-glucose-field-high text-glucose-field-high-foreground",
    "very-high": "bg-glucose-field-very-high text-glucose-field-very-high-foreground",
    old: "bg-glucose-field-old text-glucose-field-old-foreground",
    none: "bg-glucose-field-none text-glucose-field-none-foreground",
    unset: "bg-glucose-field-unset text-glucose-field-unset-foreground",
  };

  /** Long enough to be spoken; after it the reading is on the page once, as the name of the field. */
  const ANNOUNCED_MS = 10_000;
  // Derived, so that a change of another prop with the same words does not speak them again.
  const words = $derived(announcement);
  let announced = $state("");
  // The field can take the place of the tile while the page is open, which is no new reading.
  let spoken = untrack(() => announcement);
  $effect(() => {
    if (words === spoken) return;
    spoken = words;
    announced = words;
    const timer = setTimeout(() => (announced = ""), ANNOUNCED_MS);
    return () => clearTimeout(timer);
  });

  /** Advance widths of Cabin's figures and of the letters of LOW and HIGH at weight 600, in em. */
  const ADVANCES: Record<string, number> = {
    "1": 0.325,
    ".": 0.175,
    ",": 0.175,
    "–": 0.5,
    L: 0.46,
    O: 0.72,
    W: 0.94,
    H: 0.68,
    I: 0.26,
    G: 0.69,
  };
  const valueWidth = $derived(
    [...text.value].reduce((sum, character) => sum + (ADVANCES[character] ?? 0.52), 0)
  );
  const arrows = $derived(text.direction === null ? 0 : directionArrowCount(text.direction));
</script>

<div
  data-slot="glucose-field"
  data-tone={text.tone}
  class="field {tones[text.tone]} {className}"
  class:many={arrows > 1}
  class:unitless={text.unit === null}
  style:--value-width={valueWidth}
  style:--arrows={arrows}
  style:--ring="var(--glucose-field-{text.tone}-foreground)"
>
  <span role="status" aria-live="polite" aria-atomic="true" class="sr-only">{announced}</span>
  {#if leading}
    <div class="leading md:hidden" data-part="leading">{@render leading()}</div>
  {/if}
  <div role="img" aria-label={text.name} aria-busy={text.loading} class="face">
    <div class="top" class:inset={leading}>
      <span class="title" data-part="title">Current glucose</span>
      {#if text.disconnected}
        <span class="status" data-part="status" data-testid="field-connection">No connection</span>
      {:else if text.battery}
        {@const BatteryIcon = text.battery.icon}
        <span class="status battery" data-part="status" data-testid="field-battery">
          {#if text.battery.low}
            <TriangleAlert class="size-[1em] shrink-0" data-testid="field-battery-low" />
          {/if}
          <BatteryIcon class="size-[1.2em] shrink-0" />
          {text.battery.text}
        </span>
      {/if}
    </div>

    <div class="reading">
      {#if text.loading}
        <span class="placeholder value-placeholder" data-part="value"></span>
      {:else}
        <span
          class="value"
          class:dash={text.tone === "none"}
          data-part="value"
          data-testid="field-value"
        >
          {text.value}
        </span>
        <span class="beside">
          {#if text.unit}
            <span class="unit" data-part="unit" data-testid="field-unit">{text.unit}</span>
          {/if}
          {#if text.direction !== null}
            <span class="arrow" data-part="arrow" data-testid="field-arrow">
              <TrendArrow direction={text.direction} size="var(--field-arrow)" strokeWidth={4.25} />
            </span>
          {/if}
        </span>
      {/if}
    </div>

    <p class="word" data-part="word" data-testid="field-word">
      {#if text.loading}
        <span class="placeholder w-24">&nbsp;</span>
      {:else}
        {text.word}
      {/if}
    </p>
    <div class="line">
      {#if text.loading}
        <span class="placeholder w-32">&nbsp;</span>
      {:else}
        {#if text.detail}
          <span
            class="detail"
            class:full={text.shortDetail}
            data-part="detail"
            data-testid="field-detail"
          >
            {text.detail}
          </span>
        {/if}
        {#if text.shortDetail}
          <span class="detail short" data-part="detail">{text.shortDetail}</span>
        {/if}
        {#if text.age}
          <span class="age" data-part="age" data-testid="field-age">
            {#if text.disconnected}
              <WifiOff class="mr-1 inline size-[1em] align-[-0.12em]" />
            {/if}<span class:whole={text.barAge}>{text.age}</span>{#if text.barAge}
              <span class="in-bar">{text.barAge}</span>
            {/if}
          </span>
        {/if}
        {#if !text.detail && !text.age}
          <!-- Holds the height of the line. -->
          <span>&nbsp;</span>
        {/if}
      {/if}
    </div>
  </div>
</div>

<style>
  /* The number is sized to the width that is left beside the unit and the arrow, so three figures,
     14.2 and HIGH all fit the narrowest field. The words take the reader's text size and wrap. */
  .field {
    --pad: 1rem;
    --row-unit-room: 4.5rem;
    --unit-room: var(--row-unit-room);
    --value-max: 148px;
    --arrow-one: 66px;
    --arrow-many: 44px;
    --arrow-width: calc(var(--arrow-one) * 0.85);
    --beside: max(var(--unit-room), calc(0.875rem + var(--arrow-width)));
    container-type: inline-size;
    position: relative;
    isolation: isolate;
    height: 100%;
  }

  /* The colour is on its own box, which can be wider than the field when that is the bar. */
  .field::before {
    content: "";
    position: absolute;
    inset: 0 0 0 calc(-1 * var(--grow, 0px));
    z-index: -1;
    border-radius: inherit;
    background: inherit;
  }

  .field [data-part] {
    transform-origin: 0 0;
  }

  .leading {
    position: absolute;
    top: 0.375rem;
    left: 0.375rem;
    z-index: 10;
  }

  .in-bar {
    display: none;
  }

  .field.many {
    --arrow-width: calc(var(--arrow-many) * 0.85 * var(--arrows));
  }

  .field.unitless {
    --unit-room: 0px;
  }

  .face {
    display: flex;
    flex-direction: column;
    padding: 0 var(--pad) 1.125rem;
  }

  .top {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-start;
    justify-content: flex-end;
    gap: 0.25rem 0.75rem;
    min-height: 4.125rem;
    padding-block: 1rem;
  }

  .top.inset {
    padding-left: 2.5rem;
  }

  .title {
    display: none;
    font-size: 0.875rem;
    font-weight: 500;
    line-height: 1.25;
  }

  .status {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    font-size: 0.875rem;
    font-weight: 600;
    line-height: 1.25;
  }

  .battery {
    font-size: 0.75rem;
    font-weight: 500;
  }

  /* The row is as high as three figures in this width need, whatever it holds, so the field keeps
     its height when a dash, HIGH or the placeholder takes the place of a number. */
  .reading {
    --row-size: clamp(
      1.5rem,
      calc((100cqw - 2 * var(--pad) - var(--row-unit-room)) / 1.56),
      var(--value-max)
    );
    display: flex;
    gap: 0.875rem;
    height: 0.71em;
    margin-top: calc(var(--row-size) * 0.71 - 0.71em);
    font-size: clamp(
      1.5rem,
      calc((100cqw - 2 * var(--pad) - var(--beside)) / var(--value-width)),
      var(--row-size)
    );
  }

  .value {
    font-weight: 600;
    font-variant-numeric: lining-nums;
    letter-spacing: -0.022em;
    line-height: 0.71;
    white-space: nowrap;
    text-box: trim-both cap alphabetic;
    /* The side bearing of a figure this large sets it visibly inside the words below it. */
    margin-left: -0.03em;
  }

  .value.dash {
    margin-left: 0.012em;
  }

  .beside {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    justify-content: space-between;
  }

  .unit {
    font-size: 1.0625rem;
    font-weight: 600;
    line-height: 1;
    white-space: nowrap;
    text-box: trim-both cap alphabetic;
  }

  /* An icon's box is wider than the arrow in it, so its margins are taken in to the drawn part. */
  .arrow {
    --field-arrow: var(--arrow-one);
    display: flex;
    gap: calc(var(--field-arrow) * 0.12);
    margin: auto 0 calc(var(--field-arrow) * -0.16) calc(var(--field-arrow) * -0.12);
    font-weight: 600;
  }

  .many .arrow {
    --field-arrow: var(--arrow-many);
  }

  .arrow :global(svg) {
    stroke-linecap: butt;
    stroke-linejoin: miter;
  }

  .word {
    align-self: flex-start;
    max-width: 100%;
    margin-top: 1.5rem;
    font-size: 1.375rem;
    font-weight: 700;
    line-height: 1.2;
    letter-spacing: -0.01em;
    overflow-wrap: anywhere;
    hyphens: auto;
    text-box: trim-both cap alphabetic;
  }

  [data-tone="old"] :is(.word, .age),
  [data-tone="none"] :is(.word, .title) {
    color: var(--glucose-field-strong);
  }

  .line {
    display: flex;
    flex-wrap: wrap;
    justify-content: space-between;
    gap: 0.625rem 1rem;
    margin-top: 0.9375rem;
    font-size: 1rem;
    line-height: 1.25;
  }

  .line > * {
    min-width: 0;
    overflow-wrap: anywhere;
    hyphens: auto;
    text-box: trim-both cap alphabetic;
  }

  .detail {
    font-weight: 500;
  }

  .detail::first-letter {
    text-transform: uppercase;
  }

  .age {
    font-weight: 600;
  }

  .detail.short {
    display: none;
  }

  .placeholder {
    display: block;
    text-box: trim-both cap alphabetic;
    border-radius: 0.375rem;
    background: color-mix(in oklab, currentColor 16%, transparent);
  }

  .value-placeholder {
    width: 1.4em;
    height: 100%;
  }

  @container (max-width: 259px) {
    .detail.full {
      display: none;
    }

    .detail.short {
      display: block;
    }
  }

  @media (min-width: 768px) {
    .field {
      --pad: 1.25rem;
      --row-unit-room: 4rem;
      --value-max: 98px;
      --arrow-one: 49px;
      --arrow-many: 33px;
    }

    .face {
      padding-bottom: 1.25rem;
    }

    .top,
    .top.inset {
      min-height: 3.375rem;
      padding-left: 0;
      justify-content: space-between;
    }

    .title {
      display: block;
    }

    .reading {
      gap: 0.75rem;
    }

    .unit {
      font-size: 0.875rem;
    }

    .word {
      margin-top: 1.375rem;
      font-size: 1.125rem;
    }

    .line {
      margin-top: 0.75rem;
      font-size: 0.875rem;
    }
  }

  /* The bar. The attributes of the field are set by followScroll. The one of the page, for a screen
     too low for the field, is there before the first paint (app.html). */
  .field:global(:is([data-moving], [data-bar], :root[data-low-screen] [data-slot="glucose-bar"] *))
    .whole {
    display: none;
  }

  .field:global(:is([data-moving], [data-bar], :root[data-low-screen] [data-slot="glucose-bar"] *))
    .in-bar {
    display: inline;
  }

  .field:global(:is([data-bar], :root[data-low-screen] [data-slot="glucose-bar"] *)) {
    display: flex;
    flex-direction: column;
    align-items: flex-end;
    justify-content: flex-end;

    .face {
      flex-flow: row wrap;
      align-items: center;
      align-content: center;
      gap: 0.25rem 0.625rem;
      box-sizing: border-box;
      width: 100%;
      min-height: 56px;
      padding: 0.5rem 1rem;
    }

    @media (max-width: 767.98px) {
      .face:has(.inset) {
        min-height: max(56px, 3rem);
        padding-left: 3.25rem;
      }

      .leading {
        top: auto;
        bottom: 0;
        display: flex;
        align-items: center;
        height: var(--glucose-bar-height, 56px);
      }
    }

    .top,
    .detail {
      display: none;
    }

    .reading {
      align-items: center;
      gap: 0.375rem;
      height: auto;
      margin: 0;
      font-size: min(1.9375rem, 39px);
    }

    .value-placeholder {
      height: 0.71em;
    }

    .beside {
      flex-direction: row;
      align-items: center;
      gap: 0.5rem;
    }

    .unit {
      font-size: min(0.75rem, 18px);
    }

    .arrow {
      --field-arrow: min(1.5625rem, 34px);
      margin: 0 -0.125rem;
    }

    .word {
      align-self: auto;
      margin: 0;
      font-size: min(0.9375rem, 24px);
    }

    .line {
      display: contents;
    }

    .age {
      margin-left: auto;
      font-size: min(0.8125rem, 21px);
    }
  }

  @media (min-width: 768px) {
    .field:global(:is([data-bar], :root[data-low-screen] [data-slot="glucose-bar"] *)) {
      .face {
        min-height: 44px;
      }

      .reading {
        font-size: min(1.75rem, 35px);
      }
    }

    /* A third of a narrow dashboard does not hold the bar on one line. */
    .field:global(:is([data-bar], :root[data-low-screen] [data-slot="glucose-bar"] *)[data-grows])
      .face {
      width: max(100%, min(19.75rem, 420px));
    }
  }

  /* A phone on its side has the room for the change. */
  @media (min-width: 560px) and (max-width: 767.98px) and (max-height: 479.98px) {
    .field:global(:is([data-bar], :root[data-low-screen] [data-slot="glucose-bar"] *))
      .detail:not(.short) {
      display: block;
    }
  }
</style>
