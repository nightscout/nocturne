<!--
  A published story, played read-only: no share, no close and no call to the API. The slides keep
  "your"; the top bar names it as a shared year in review.
-->
<script lang="ts">
  import type { WrappedStory } from "@nocturne/api-client";
  import StoryPlayer from "../engine/StoryPlayer.svelte";
  import { chapterTitle } from "../engine/chapter-titles.svelte.js";
  import type { FieldDot } from "../engine/dot-field.svelte.js";
  import {
    storyChapters,
    storyEntries,
    type SlideEntry,
    type StoryEntry,
  } from "../engine/story.js";
  import Slide from "../slides/Slide.svelte";
  import SlideBody from "../slides/SlideBody.svelte";
  import { slideLabel } from "../slides/names.svelte.js";
  import CallToAction from "./CallToAction.svelte";
  import { isCallToAction, isStoryEntry, publicSlides, type PublicSlide } from "./public-link.js";

  let {
    story,
    referralLink,
    title,
  }: { story: WrappedStory; referralLink: string | null; title: string } = $props();

  const slides = $derived(publicSlides(story, referralLink));
  const chapters = $derived(storyChapters(storyEntries(story.slides ?? [])));
  const dots: FieldDot[] = $derived(
    (story.dots ?? []).map((d) => ({ day: d.day ?? 0, minute: d.minute ?? 0, mgdl: d.mgdl ?? 0 }))
  );

  function entryLabel(entry: StoryEntry<PublicSlide>): string {
    const chapter = chapterTitle(entry.chapter, slides);
    if (entry.type === "card") return chapter;
    const shown = entry.slide;
    if (isCallToAction(shown)) return "Make your own year in review";
    return slideLabel(shown.kind) || chapter;
  }
</script>

<StoryPlayer
  {slides}
  year={story.year ?? 0}
  {dots}
  days={story.days?.length ?? 0}
  rangeLowMgdl={story.rangeLowMgdl ?? 70}
  rangeHighMgdl={story.rangeHighMgdl ?? 180}
  label={entryLabel}
  closeHref={null}
  {title}
>
  {#snippet slide(entry: SlideEntry<PublicSlide>)}
    {#if isCallToAction(entry.slide)}
      <SlideBody class="items-center justify-center pb-16">
        <!-- The sunrise is too light behind white text; the panel's own ground needs no text shadow. -->
        <CallToAction
          href={entry.slide.href}
          class="wrapped-rise rounded-2xl border border-(--story-ink)/28 bg-[#0e1534]/78 px-6 py-7 text-shadow-none"
        />
      </SlideBody>
    {:else if isStoryEntry(entry)}
      <Slide {entry} {story} {chapters} />
    {/if}
  {/snippet}
</StoryPlayer>
