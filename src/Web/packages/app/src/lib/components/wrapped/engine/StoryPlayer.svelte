<!--
  The full-screen story: one sky, one field of dots and one slide at a time. It inserts a chapter
  card where the chapter changes, moves on by itself after each entry's seconds, and takes taps,
  holds, arrow keys and space.
-->
<script lang="ts" generics="T extends StorySlide">
  import type { Snippet } from "svelte";
  import { prefersReducedMotion } from "svelte/motion";
  import { fade } from "svelte/transition";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import ChevronLeft from "@lucide/svelte/icons/chevron-left";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Pause from "@lucide/svelte/icons/pause";
  import Play from "@lucide/svelte/icons/play";
  import X from "@lucide/svelte/icons/x";
  import ChapterCard from "./ChapterCard.svelte";
  import ChapterClock from "./ChapterClock.svelte";
  import DotField from "./DotField.svelte";
  import Sky from "./Sky.svelte";
  import StoryProgress from "./StoryProgress.svelte";
  import { CHAPTERS, chapterTitle } from "./chapters.svelte.js";
  import type { FieldDot, Registry } from "./dot-field.svelte.js";
  import { advance, frameSeconds } from "./frame-clock.js";
  import { progressGroups, storyEntries, type SlideEntry, type StoryEntry, type StorySlide } from "./story.js";

  interface Props {
    /** The composed story from the API, in order, without chapter cards. */
    slides: readonly T[];
    year: number;
    dots: readonly FieldDot[];
    /** Days in the story's window. */
    days: number;
    rangeLowMgdl: number;
    rangeHighMgdl: number;
    /** Renders one API slide. Pass `entry` to `plot` as the slide key. */
    slide: Snippet<[entry: SlideEntry<T>]>;
    /** Extra buttons in the top bar, such as share, for the current entry. */
    tools?: Snippet<[entry: StoryEntry<T>]>;
    /** The accessible name of an entry's region; the chapter title by default. */
    label?: (entry: StoryEntry<T>) => string;
    /** The current entry's index in `storyEntries(slides)`. */
    index?: number;
    paused?: boolean;
    /** Where the close button and Escape go. */
    closeHref?: string;
    registry?: Registry;
  }

  let {
    slides,
    year,
    dots,
    days,
    rangeLowMgdl,
    rangeHighMgdl,
    slide,
    tools,
    label = (entry) => chapterTitle(entry.chapter),
    index = $bindable(0),
    paused = $bindable(false),
    closeHref = resolve("/(authenticated)"),
    registry,
  }: Props = $props();

  /** A press held longer than this pauses instead of moving on. */
  const HOLD_MS = 220;
  /** The share of the stage's width, from the left, a tap goes back on. */
  const BACK_ZONE = 0.3;

  const entries = $derived(storyEntries(slides));
  const groups = $derived(progressGroups(entries));
  const current = $derived(Math.max(0, Math.min(index, entries.length - 1)));
  const entry = $derived(entries[current]);
  const look = $derived(CHAPTERS[entry?.chapter ?? "Cover"]);

  let progress = $state(0);
  let held = $state(false);
  let hidden = $state(false);
  /** Focus is on something inside the slide, so a keyboard or screen reader user is reading it. */
  let reading = $state(false);
  let root: HTMLElement | undefined = $state();
  let stage: HTMLElement | undefined = $state();

  const announcement = $derived(
    entry ? `Slide ${current + 1} of ${entries.length}: ${label(entry)}` : "",
  );

  /** Set when focus was in the slide that is leaving, so the next slide takes it. */
  let focusNext = false;

  function go(to: number) {
    const next = Math.max(0, Math.min(entries.length - 1, to));
    if (next === current) return;
    focusNext = !!stage && stage.contains(document.activeElement);
    index = next;
    progress = 0;
    reading = false;
  }

  /** The slide's own section only holds focus between slides; a control inside it is being read. */
  function readingAt(el: EventTarget | null): boolean {
    return el instanceof Element && !!stage?.contains(el) && !el.matches(".slide");
  }

  function takeFocus(el: HTMLElement) {
    if (!focusNext) return;
    focusNext = false;
    el.focus({ preventScroll: true });
  }

  $effect(() => {
    let frame = 0;
    let before = performance.now();
    const step = (now: number) => {
      const dt = frameSeconds(before, now);
      before = now;
      const at = entries[current];
      if (at && !paused && !held && !hidden && !reading) {
        progress = advance(progress, dt, at.seconds);
        if (progress >= 1 && current < entries.length - 1) go(current + 1);
      }
      frame = requestAnimationFrame(step);
    };
    frame = requestAnimationFrame(step);
    return () => cancelAnimationFrame(frame);
  });

  $effect(() => {
    root?.focus({ preventScroll: true });
  });

  const INTERACTIVE = "a, button, input, select, textarea, label, summary, [contenteditable], [data-story-controls]";

  let downAt = 0;
  let tracking = false;
  let holdTimer: ReturnType<typeof setTimeout> | undefined;

  function pointerDown(event: PointerEvent) {
    tracking = event.button === 0 && !(event.target as Element | null)?.closest(INTERACTIVE);
    if (!tracking) return;
    downAt = performance.now();
    holdTimer = setTimeout(() => (held = true), HOLD_MS);
  }

  function pointerUp(event: PointerEvent) {
    clearTimeout(holdTimer);
    const wasHold = held || performance.now() - downAt > HOLD_MS;
    held = false;
    if (!tracking || wasHold) return;
    tracking = false;
    const box = (event.currentTarget as HTMLElement).getBoundingClientRect();
    go(event.clientX - box.left < box.width * BACK_ZONE ? current - 1 : current + 1);
  }

  function pointerCancel() {
    clearTimeout(holdTimer);
    held = false;
    tracking = false;
  }

  function keyDown(event: KeyboardEvent) {
    if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey) return;
    const target = event.target as Element | null;
    const typing = !!target?.closest("input, select, textarea, [contenteditable]");
    if (typing) return;
    switch (event.key) {
      case "ArrowRight":
      case "PageDown":
        event.preventDefault();
        go(current + 1);
        break;
      case "ArrowLeft":
      case "PageUp":
        event.preventDefault();
        go(current - 1);
        break;
      case " ":
        // Space presses a focused button or link; elsewhere it pauses.
        if (target?.closest("a, button, summary")) return;
        event.preventDefault();
        paused = !paused;
        break;
      case "Escape":
        event.preventDefault();
        void goto(closeHref);
        break;
    }
  }
</script>

<svelte:window onkeydown={keyDown} />
<svelte:document onvisibilitychange={() => (hidden = document.hidden)} />

<div class="wrapped-story dark" class:dawn={look.sky.light > 0.5} style:--chapter-accent={look.accent}>
  <Sky chapter={entry?.chapter ?? "Cover"} />
  <DotField slide={entry} {dots} {days} {rangeLowMgdl} {rangeHighMgdl} light={look.sky.light} {registry} />

  <main class="frame" bind:this={root} tabindex="-1" aria-label="Your {year}">
    <header class="chrome">
      <StoryProgress {groups} {current} {progress} />
      <div class="chrome-row">
        <span class="year">Your {year}</span>
        <div class="tools" data-story-controls>
          {#if entry && tools}{@render tools(entry)}{/if}
          <ChapterClock time={look.clock} />
          <button
            type="button"
            class="tool sr-only focus-visible:not-sr-only"
            onclick={() => go(current - 1)}
            disabled={current === 0}
            aria-label="Previous slide"
          >
            <ChevronLeft size={20} aria-hidden="true" />
          </button>
          <button
            type="button"
            class="tool sr-only focus-visible:not-sr-only"
            onclick={() => go(current + 1)}
            disabled={current >= entries.length - 1}
            aria-label="Next slide"
          >
            <ChevronRight size={20} aria-hidden="true" />
          </button>
          <button type="button" class="tool" onclick={() => (paused = !paused)} aria-label={paused ? "Play" : "Pause"}>
            {#if paused}<Play size={18} aria-hidden="true" />{:else}<Pause size={18} aria-hidden="true" />{/if}
          </button>
          <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- closeHref is resolved by default and by callers -->
          <a class="tool" href={closeHref} aria-label="Close">
            <X size={20} aria-hidden="true" />
          </a>
        </div>
      </div>
    </header>

    <p class="sr-only" aria-live="polite" aria-atomic="true">{announcement}</p>

    <!-- Taps and holds are a pointer shortcut; the keys and the buttons above do the same. -->
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <div
      class="stage"
      bind:this={stage}
      onpointerdown={pointerDown}
      onpointerup={pointerUp}
      onpointercancel={pointerCancel}
      onpointerleave={pointerCancel}
      onfocusin={(event) => (reading = readingAt(event.target))}
      onfocusout={(event) => (reading = readingAt(event.relatedTarget))}
    >
      {#if entry}
        {#key entry}
          <section
            class="slide"
            aria-label={label(entry)}
            tabindex="-1"
            {@attach takeFocus}
            out:fade={{ duration: prefersReducedMotion.current ? 0 : 280 }}
          >
            {#if entry.type === "card"}
              <ChapterCard chapter={entry.chapter} slide={entry} />
            {:else}
              {@render slide(entry)}
            {/if}
          </section>
        {/key}
      {/if}
    </div>
  </main>
</div>

<style>
  .wrapped-story {
    --story-ink: #f8fafc;
    position: fixed;
    inset: 0;
    overflow: hidden;
    color: var(--story-ink);
    background: #070c20;
    overscroll-behavior: none;
    font-variant-numeric: tabular-nums;
    -webkit-font-smoothing: antialiased;
  }
  .frame {
    position: relative;
    z-index: 2;
    height: 100dvh;
    width: min(100vw, calc(100dvh * 9 / 16));
    margin: 0 auto;
    display: flex;
    flex-direction: column;
    outline: none;
  }
  .chrome {
    position: relative;
    z-index: 2;
    padding: max(14px, env(safe-area-inset-top)) 16px 0;
  }
  .chrome-row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    margin-top: 12px;
  }
  .year {
    font-size: 14px;
    font-weight: 600;
    color: color-mix(in oklab, var(--story-ink) 78%, transparent);
  }
  .tools {
    display: flex;
    align-items: center;
    gap: 6px;
  }
  .tool {
    display: grid;
    place-items: center;
    width: 44px;
    height: 44px;
    border-radius: 9999px;
    color: var(--story-ink);
    background: transparent;
    border: 0;
    cursor: pointer;
    transition: background-color 200ms ease;
  }
  .tool:hover {
    background: color-mix(in oklab, var(--story-ink) 12%, transparent);
  }
  .tool:disabled {
    opacity: 0.4;
    cursor: default;
  }
  .stage {
    position: relative;
    flex: 1;
    cursor: pointer;
    user-select: none;
    -webkit-user-select: none;
    touch-action: manipulation;
  }
  .slide {
    position: absolute;
    inset: 0;
    outline: none;
  }
  /* A dawn sky is too light behind white text without a shade under it. */
  .wrapped-story.dawn :global(.slide-body) {
    text-shadow:
      0 1px 14px rgb(7 12 32 / 0.75),
      0 0 2px rgb(7 12 32 / 0.6);
  }

  /* The story's shared voice for every slide: focus, a hairline lead, a heavy figure with its
     unit, a plain body line, a caption, pill buttons, and entrances that play only where the
     reader allows motion. */
  .wrapped-story :global {
    ::selection {
      background: color-mix(in oklab, var(--chapter-accent) 45%, transparent);
      color: var(--story-ink);
    }
    :focus-visible {
      outline: 2px solid var(--chapter-accent);
      outline-offset: 3px;
      border-radius: 6px;
    }
    .slide-body {
      position: absolute;
      inset: 0;
      padding: 22px 24px 0;
      display: flex;
      flex-direction: column;
    }
    .lead {
      margin: 0;
      font-family: var(--font-brand);
      font-weight: 220;
      font-size: 30px;
      line-height: 1.14;
      letter-spacing: -0.02em;
      text-wrap: balance;
    }
    .lead em {
      font-style: normal;
      font-weight: 600;
      color: var(--chapter-accent);
    }
    .fig {
      font-weight: 700;
      font-size: 84px;
      line-height: 0.95;
      letter-spacing: -0.04em;
      font-variant-numeric: tabular-nums;
    }
    .fig-unit {
      font-weight: 600;
      font-size: 22px;
      letter-spacing: 0;
    }
    .body {
      margin: 0;
      font-size: 17px;
      line-height: 1.45;
      color: color-mix(in oklab, var(--story-ink) 82%, transparent);
      max-width: 24em;
      text-wrap: pretty;
    }
    .caption {
      font-size: 12px;
      font-weight: 500;
      color: color-mix(in oklab, var(--story-ink) 64%, transparent);
    }
    .pill {
      display: inline-flex;
      align-items: center;
      gap: 8px;
      height: 44px;
      padding: 0 18px;
      border-radius: 9999px;
      font-weight: 600;
      font-size: 15px;
      cursor: pointer;
      background: var(--story-ink);
      color: #0b1120;
      border: 0;
      transition:
        transform 160ms ease,
        background-color 200ms ease;
    }
    .pill:hover {
      background: #fff;
    }
    .pill:active {
      transform: scale(0.97);
    }
    .pill-ghost {
      background: transparent;
      color: var(--story-ink);
      border: 1px solid color-mix(in oklab, var(--story-ink) 50%, transparent);
    }
    .pill-ghost:hover {
      background: color-mix(in oklab, var(--story-ink) 12%, transparent);
    }
  }

  @media (prefers-reduced-motion: no-preference) {
    .wrapped-story :global {
      .rise {
        animation: wrapped-rise 900ms cubic-bezier(0.16, 1, 0.3, 1) both;
        animation-delay: var(--d, 0ms);
      }
      .bloom {
        animation: wrapped-bloom 1400ms cubic-bezier(0.16, 1, 0.3, 1) both;
        animation-delay: var(--d, 0ms);
      }
      .draw {
        stroke-dasharray: var(--len, 2000);
        animation: wrapped-draw var(--t, 2400ms) cubic-bezier(0.33, 1, 0.68, 1) both;
        animation-delay: var(--d, 0ms);
      }
      .light-up {
        animation: wrapped-light-up 500ms ease-out both;
        animation-delay: var(--d, 0ms);
      }
      .grow-x {
        transform-origin: left center;
        animation: wrapped-grow-x var(--t, 1600ms) cubic-bezier(0.16, 1, 0.3, 1) both;
        animation-delay: var(--d, 0ms);
      }
      .grow-y {
        transform-origin: center bottom;
        animation: wrapped-grow-y var(--t, 1400ms) cubic-bezier(0.16, 1, 0.3, 1) both;
        animation-delay: var(--d, 0ms);
      }
      .twinkle {
        animation: wrapped-twinkle 2.6s ease-in-out infinite;
        animation-delay: var(--d, 0ms);
      }
    }
  }

  @keyframes -global-wrapped-rise {
    from {
      opacity: 0;
      transform: translateY(18px);
      filter: blur(6px);
    }
  }
  @keyframes -global-wrapped-bloom {
    from {
      opacity: 0;
      transform: scale(0.92);
      filter: blur(14px);
    }
  }
  @keyframes -global-wrapped-draw {
    from {
      stroke-dashoffset: var(--len, 2000);
    }
  }
  @keyframes -global-wrapped-light-up {
    from {
      opacity: 0.12;
    }
  }
  @keyframes -global-wrapped-grow-x {
    from {
      transform: scaleX(0);
    }
  }
  @keyframes -global-wrapped-grow-y {
    from {
      transform: scaleY(0);
    }
  }
  @keyframes -global-wrapped-twinkle {
    50% {
      opacity: 0.35;
    }
  }
</style>
