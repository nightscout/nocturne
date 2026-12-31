<!-- The owner's last page in the player, with two buttons as long as the share view's. -->
<script lang="ts">
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import Share2 from "@lucide/svelte/icons/share-2";
  import { Button } from "#lib/components/ui/button/index.js";
  import StoryPlayer from "../engine/StoryPlayer.svelte";
  import type { SlideEntry } from "../engine/story.js";
  import Slide from "./Slide.svelte";

  let { story }: { story: WrappedStory } = $props();
</script>

<StoryPlayer
  slides={(story.slides ?? []).filter((slide) => slide.kind === WrappedSlideKind.Coda)}
  year={2026}
  dots={(story.dots ?? []).map((d) => ({ day: d.day!, minute: d.minute!, mgdl: d.mgdl! }))}
  days={365}
  rangeLowMgdl={70}
  rangeHighMgdl={180}
>
  {#snippet slide(entry: SlideEntry<WrappedSlide>)}
    <Slide {entry} {story} chapters={[]}>
      {#snippet codaActions()}
        <Button><Share2 size={18} aria-hidden="true" />Share your card</Button>
        <Button variant="secondary">
          <Share2 size={18} aria-hidden="true" />Share your whole year
        </Button>
      {/snippet}
    </Slide>
  {/snippet}
</StoryPlayer>
