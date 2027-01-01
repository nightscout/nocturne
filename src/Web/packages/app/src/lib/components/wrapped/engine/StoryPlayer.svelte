<!--
  The full-screen story: one sky, one field of dots and one slide at a time. It inserts a chapter
  card where the chapter changes, moves on by itself after each entry's seconds, and takes taps,
  holds, arrow keys and space.
-->
<script lang="ts" generics="T extends StorySlide">
  import type { Snippet } from "svelte";
  import { prefersReducedMotion } from "svelte/motion";
  import { SvelteMap } from "svelte/reactivity";
  import { fade } from "svelte/transition";
  import { resolve } from "$app/paths";
  import ChevronLeft from "@lucide/svelte/icons/chevron-left";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Pause from "@lucide/svelte/icons/pause";
  import Play from "@lucide/svelte/icons/play";
  import X from "@lucide/svelte/icons/x";
  import { Button } from "#lib/components/ui/button/index.js";
  import ChapterCard from "./ChapterCard.svelte";
  import ChapterClock from "./ChapterClock.svelte";
  import DotField from "./DotField.svelte";
  import Sky from "./Sky.svelte";
  import StoryProgress from "./StoryProgress.svelte";
  import { COVER_CHAPTER } from "./chapter-ids.js";
  import { CHAPTERS, isDawn } from "./chapters.js";
  import { chapterTitle } from "./chapter-titles.svelte.js";
  import type { FieldDot, Registry } from "./dot-field.svelte.js";
  import { advance, frameSeconds } from "./frame-clock.js";
  import type { Mouse } from "./push.js";
  import { followWords } from "./shade.js";
  import { slideSection } from "./slide-sections.js";
  import { KEY_BACK, KEY_CLOSE, KEY_NEXT, KEY_PAUSE } from "./keys.js";
  import {
    progressGroups,
    storyEntries,
    type SlideEntry,
    type StoryEntry,
    type StorySlide,
  } from "./story.js";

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
    /** Where the close button and Escape go; null leaves the story with no close button. */
    closeHref?: string | null;
    /** The top bar's label and the story's accessible name; "Your {year}" by default. */
    title?: string;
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
    label = (entry) => chapterTitle(entry.chapter, slides),
    index = $bindable(0),
    paused = $bindable(false),
    closeHref = resolve("/(authenticated)"),
    title,
    registry,
  }: Props = $props();

  const heading = $derived(title ?? `Your ${year}`);

  /** A press held longer than this pauses instead of moving on. */
  const HOLD_MS = 220;
  /** The share of the stage's width, from the left, a tap goes back on. */
  const BACK_ZONE = 0.3;

  const entries = $derived(storyEntries(slides));
  const groups = $derived(progressGroups(entries));
  const current = $derived(Math.max(0, Math.min(index, entries.length - 1)));
  const entry = $derived(entries[current]);
  const look = $derived(CHAPTERS[entry?.chapter ?? COVER_CHAPTER]);
  /** The story's horizon palettes in the order its chapters come. */
  const palettes = $derived([...new Set(entries.map((e) => CHAPTERS[e.chapter].palette))]);

  let progress = $state(0);
  /** Where the words of each page shown end, as a share of the screen's height. */
  const wordsEnds = new SvelteMap<object, number>();
  let held = $state(false);
  let hidden = $state(false);
  /** Focus is on something inside the slide, so a keyboard or screen reader user is reading it. */
  let reading = $state(false);
  let root: HTMLElement | undefined = $state();
  let stage: HTMLElement | undefined = $state();
  let close: HTMLElement | null = $state(null);

  const announcement = $derived(
    entry ? `Slide ${current + 1} of ${entries.length}: ${label(entry)}` : ""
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

  const INTERACTIVE =
    "a, button, input, select, textarea, label, summary, [contenteditable], [data-story-controls]";

  let downAt = 0;
  let tracking = false;
  let holdTimer: ReturnType<typeof setTimeout> | undefined;

  function pointerDown(event: PointerEvent) {
    tracking =
      event.button === 0 && !(event.target instanceof Element && event.target.closest(INTERACTIVE));
    if (!tracking) return;
    downAt = performance.now();
    holdTimer = setTimeout(() => (held = true), HOLD_MS);
  }

  function pointerUp(event: PointerEvent) {
    clearTimeout(holdTimer);
    const wasHold = held || performance.now() - downAt > HOLD_MS;
    held = false;
    if (!tracking || wasHold || !(event.currentTarget instanceof Element)) return;
    tracking = false;
    const box = event.currentTarget.getBoundingClientRect();
    go(event.clientX - box.left < box.width * BACK_ZONE ? current - 1 : current + 1);
  }

  function pointerCancel() {
    clearTimeout(holdTimer);
    held = false;
    tracking = false;
  }

  /** Read by the dot field each frame, so a move of the mouse runs nothing but this. */
  let mouse: Mouse | undefined;

  /** Whether the mouse is over the story itself: an open share view is in the story's element too. */
  function overStory({ target, currentTarget }: PointerEvent): boolean {
    return (
      target === currentTarget ||
      (target instanceof Element && (!!root?.contains(target) || !!target.closest(".sky")))
    );
  }

  function mouseMoved(event: PointerEvent) {
    mouse =
      event.pointerType === "mouse" && overStory(event)
        ? { x: event.clientX, y: event.clientY, pressed: (event.buttons & 1) === 1 }
        : undefined;
  }

  function keyDown(event: KeyboardEvent) {
    if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey) return;
    const target = event.target instanceof Element ? event.target : null;
    const typing = !!target?.closest("input, select, textarea, [contenteditable]");
    if (typing) return;
    if (KEY_NEXT.has(event.key)) {
      event.preventDefault();
      go(current + 1);
    } else if (KEY_BACK.has(event.key)) {
      event.preventDefault();
      go(current - 1);
    } else if (event.key === KEY_PAUSE) {
      // Space presses a focused button or link; elsewhere it pauses.
      if (target?.closest("a, button, summary")) return;
      event.preventDefault();
      paused = !paused;
    } else if (event.key === KEY_CLOSE) {
      event.preventDefault();
      close?.click();
    }
  }
</script>

<svelte:window onkeydown={keyDown} />
<svelte:document onvisibilitychange={() => (hidden = document.hidden)} />

<!-- The mouse only moves the dots; nothing here is there to be pressed. -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="wrapped-story dark"
  style:--chapter-accent={look.accent}
  onpointermove={mouseMoved}
  onpointerdown={mouseMoved}
  onpointerup={mouseMoved}
  onpointerleave={() => (mouse = undefined)}
>
  <Sky
    chapter={entry?.chapter ?? COVER_CHAPTER}
    ahead={palettes}
    wordsEnd={entry && wordsEnds.get(entry)}
  />
  <DotField
    slide={entry}
    {dots}
    {days}
    {rangeLowMgdl}
    {rangeHighMgdl}
    light={look.sky.light}
    mouse={() => mouse}
    {registry}
  />

  <main class="frame" bind:this={root} tabindex="-1" aria-label={heading}>
    <header class="chrome">
      <StoryProgress {groups} {current} {progress} />
      <div class="chrome-row">
        <span class="year">{heading}</span>
        <div class="tools" data-story-controls>
          {#if entry && tools}{@render tools(entry)}{/if}
          <ChapterClock time={look.clock} />
          <Button
            variant="overlay"
            size="icon"
            class="sr-only focus-visible:not-sr-only"
            onclick={() => go(current - 1)}
            disabled={current === 0}
            aria-label="Previous slide"
          >
            <ChevronLeft size={20} aria-hidden="true" />
          </Button>
          <Button
            variant="overlay"
            size="icon"
            class="sr-only focus-visible:not-sr-only"
            onclick={() => go(current + 1)}
            disabled={current >= entries.length - 1}
            aria-label="Next slide"
          >
            <ChevronRight size={20} aria-hidden="true" />
          </Button>
          <Button
            variant="overlay"
            size="icon"
            onclick={() => (paused = !paused)}
            aria-label={paused ? "Play" : "Pause"}
          >
            {#if paused}
              <Play size={18} aria-hidden="true" />
            {:else}
              <Pause size={18} aria-hidden="true" />
            {/if}
          </Button>
          {#if closeHref}
            <Button
              variant="overlay"
              size="icon"
              href={closeHref}
              bind:ref={close}
              aria-label="Close"
            >
              <X size={20} aria-hidden="true" />
            </Button>
          {/if}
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
          <!-- A slide that leaves keeps the colors of its own chapter until it is gone. -->
          {@const { accent } = CHAPTERS[entry.chapter]}
          {@const sky = isDawn(entry.chapter) ? "dawn" : "night"}
          <section
            class="slide"
            data-story-slide
            data-sky={sky}
            style:--chapter-accent={accent}
            {@attach slideSection(entry)}
            {@attach followWords(entry, wordsEnds)}
            aria-label={label(entry)}
            tabindex="-1"
            {@attach takeFocus}
            out:fade={{ duration: prefersReducedMotion.current ? 0 : 280 }}
          >
            {#if entry.type === "card"}
              <ChapterCard
                chapter={entry.chapter}
                title={chapterTitle(entry.chapter, slides)}
                slide={entry}
              />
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
  /* The accent and the gold as the page draws them. They are made for the sky, which forced colors
     take away: on a light palette they need more ink. A share card keeps its
     sky, and the calendar lights its days among dark columns: both read the accent itself. */
  .wrapped-story,
  .slide {
    --drawn-accent: var(--chapter-accent);
    --drawn-gold: #ffd278;
    @media (forced-colors: active) and (prefers-color-scheme: light) {
      --drawn-accent: color-mix(in srgb, var(--chapter-accent), black);
      --drawn-gold: color-mix(in srgb, #ffd278, black);
    }
  }
  .wrapped-story {
    --story-ink: #f8fafc;
    @media (forced-colors: active) {
      --story-ink: CanvasText;
    }
    position: fixed;
    inset: 0;
    overflow: hidden;
    color: var(--story-ink);
    background: #070c20;
    overscroll-behavior: none;
    font-variant-numeric: tabular-nums;
    -webkit-font-smoothing: antialiased;
    /* A word longer than a phone's width, as some translations have, breaks rather than runs off. */
    overflow-wrap: break-word;
  }
  .frame {
    position: relative;
    z-index: 2;
    height: 100dvh;
    width: min(100vw, max(100dvh * 9 / 16, 400px));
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
  /* The story's selection and focus, and the words a slide's lead picks out. */
  .wrapped-story :global {
    ::selection {
      background: color-mix(in oklab, var(--chapter-accent) 45%, transparent);
      color: var(--story-ink);
    }
    /* The story and its slides take focus from a script, for screen readers: no frame for those. */
    :focus-visible:not(main, [data-story-slide]) {
      outline: 2px solid var(--chapter-accent);
      outline-offset: 3px;
      border-radius: 6px;
    }
    em {
      font-style: normal;
      font-weight: 600;
      color: var(--chapter-accent);
    }
  }
  /* A phone held sideways: the chart stands beside the words, and both are smaller. The same query
     in the slides and the pages of this folder. */
  @media (max-height: 560px) and (min-aspect-ratio: 4 / 3) {
    .wrapped-story {
      --text-wrapped-lead: 24px;
      --text-wrapped-body: 15px;
      --text-wrapped-body--line-height: 1.35;
      --text-wrapped-fig: 56px;
    }
    .frame {
      width: min(100vw, 900px);
    }
    .chrome {
      padding-top: 10px;
    }
    .chrome-row {
      margin-top: 2px;
    }
  }
</style>
