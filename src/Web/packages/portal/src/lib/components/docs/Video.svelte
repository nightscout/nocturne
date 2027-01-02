<script lang="ts">
  import { resolve } from "$app/paths";
  import VideoPlayer from "./VideoPlayer.svelte";
  import VideoTranscript from "./VideoTranscript.svelte";

  interface Props {
    id: string;
    class?: string;
  }

  let { id, class: className = "" }: Props = $props();
</script>

<figure class="not-prose my-6 {className}">
  <VideoPlayer {id} />
  <p class="mt-2 text-sm">
    <a class="underline underline-offset-4" href={resolve("/docs/videos/[id]", { id })}>
      See this video with its chapters
    </a>
  </p>
  <VideoTranscript {id} />
</figure>
