<script lang="ts">
  import VideoWatch from "#lib/components/docs/VideoWatch.svelte";

  let { data } = $props();
</script>

<!-- Keyed, so that the player of one video does not stay for another. -->
{#key data.id}
  <VideoWatch id={data.id} shownOn={data.shownOn} />
{/key}
