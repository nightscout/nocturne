<!-- One API slide: picks the component for its kind. Chapter cards are the player's own. -->
<script lang="ts">
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import type { Snippet } from "svelte";
  import Cover from "../engine/Cover.svelte";
  import type { ChapterId } from "../engine/chapter-ids.js";
  import type { SlideEntry } from "../engine/story.js";
  import Coda from "./Coda.svelte";
  import Crew from "./Crew.svelte";
  import Growth from "./Growth.svelte";
  import Meals from "./Meals.svelte";
  import Moments from "./Moments.svelte";
  import Nights from "./Nights.svelte";
  import Numbers from "./Numbers.svelte";
  import Odd from "./Odd.svelte";
  import Rhythm from "./Rhythm.svelte";
  import Trivia from "./Trivia.svelte";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
    /** The carded chapters of the story, for the cover's contents. */
    chapters: readonly ChapterId[];
    /** Buttons under the coda's card. */
    codaActions?: Snippet;
  }

  let { entry, story, chapters, codaActions }: Props = $props();

  const K = WrappedSlideKind;
  const NUMBERS: readonly WrappedSlideKind[] = [
    K.Readings,
    K.Kit,
    K.Decisions,
    K.Loop,
    K.SharedWork,
  ];
  const MOMENTS: readonly WrappedSlideKind[] = [K.BestDay, K.LongestRun, K.FullDays, K.BestMonth];
  const RHYTHM: readonly WrappedSlideKind[] = [K.GoldenHour, K.Weekday, K.TypicalDay, K.Archetype];
  const MEALS: readonly WrappedSlideKind[] = [K.SteadyMeals, K.PreBolus, K.Walks];
  const ODD: readonly WrappedSlideKind[] = [
    K.Favourite,
    K.ClockMatch,
    K.FlattestHour,
    K.CarbNumber,
    K.SignatureBolus,
    K.Teacup,
    K.Tower,
    K.Steps,
    K.TimeZones,
    K.Heartbeats,
  ];
  const TRIVIA: readonly WrappedSlideKind[] = [
    K.NeverSeen,
    K.RepeatedDigits,
    K.DateMatch,
    K.Milestone,
    K.FiveInARow,
    K.NoonMidnight,
  ];
  const NIGHTS: readonly WrappedSlideKind[] = [
    K.Compression,
    K.BestNight,
    K.SleptSteady,
    K.BusyNight,
  ];
  const GROWTH: readonly WrappedSlideKind[] = [K.Growth, K.ComingBack];
  const CREW: readonly WrappedSlideKind[] = [K.Crew, K.Lineup];

  const kind = $derived(entry.slide.kind ?? K.Cover);
</script>

{#if kind === K.Cover}
  <Cover year={story.year ?? 0} {chapters} slides={story.slides ?? []} slide={entry} />
{:else if kind === K.Coda}
  <Coda {entry} {story} actions={codaActions} />
{:else if NUMBERS.includes(kind)}
  <Numbers {entry} {story} />
{:else if MOMENTS.includes(kind)}
  <Moments {entry} {story} />
{:else if RHYTHM.includes(kind)}
  <Rhythm {entry} {story} />
{:else if MEALS.includes(kind)}
  <Meals {entry} {story} />
{:else if ODD.includes(kind)}
  <Odd {entry} {story} />
{:else if TRIVIA.includes(kind)}
  <Trivia {entry} {story} />
{:else if NIGHTS.includes(kind)}
  <Nights {entry} {story} />
{:else if GROWTH.includes(kind)}
  <Growth {entry} {story} />
{:else if CREW.includes(kind)}
  <Crew {entry} {story} />
{/if}
