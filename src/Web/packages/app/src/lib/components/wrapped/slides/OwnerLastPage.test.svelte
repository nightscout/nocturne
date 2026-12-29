<!-- The owner's last page in the player, with two buttons as long as the share view's. -->
<script lang="ts">
  import type { WrappedSlide, WrappedStory } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import StoryPlayer from "../engine/StoryPlayer.svelte";
  import type { SlideEntry } from "../engine/story.js";
  import Slide from "./Slide.svelte";

  let { story }: { story: WrappedStory } = $props();
</script>

<StoryPlayer
  slides={story.slides ?? []}
  year={2026}
  dots={[]}
  days={365}
  rangeLowMgdl={70}
  rangeHighMgdl={180}
>
  {#snippet slide(entry: SlideEntry<WrappedSlide>)}
    <Slide {entry} {story} chapters={[]}>
      {#snippet codaActions()}
        <Button>Share your card</Button>
        <Button variant="secondary">Share your whole year</Button>
      {/snippet}
    </Slide>
  {/snippet}
</StoryPlayer>
