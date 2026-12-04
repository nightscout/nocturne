<!-- A story slide, or a chapter's card, as the player sets it at a phone's size, for a test to read what it shows. -->
<script lang="ts">
  import type { WrappedSlide, WrappedStory } from "@nocturne/api-client";
  import ChapterCard from "../engine/ChapterCard.svelte";
  import type { ChapterId } from "../engine/chapter-ids.js";
  import { slideSection } from "../engine/slide-sections.js";
  import type { SlideEntry } from "../engine/story.js";
  import Slide from "./Slide.svelte";

  let {
    entry,
    story,
    chapters = [],
    card,
    width = 390,
    height = 700,
  }: {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
    chapters?: readonly ChapterId[];
    /** A chapter's card to show in place of the slide. */
    card?: { chapter: ChapterId; title: string };
    width?: number;
    height?: number;
  } = $props();
</script>

<div class="dark relative wrap-break-word w-(--w) h-(--h)" style:--w="{width}px" style:--h="{height}px">
  <section class="absolute inset-0" data-story-slide {@attach slideSection(entry)}>
    {#if card}
      <ChapterCard chapter={card.chapter} title={card.title} slide={entry} />
    {:else}
      <Slide {entry} {story} {chapters} />
    {/if}
  </section>
</div>
