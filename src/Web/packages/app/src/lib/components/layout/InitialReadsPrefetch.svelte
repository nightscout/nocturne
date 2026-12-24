<!--
@component
Asks the document's head to start the realtime store's first reads (head-scripts.ts). The layout that
starts the store renders it, because its load also runs for pages that leave the layout, and a read
that no store takes is served to a later page as if it were new.
-->
<script lang="ts">
  let { enabled }: { enabled: boolean } = $props();
</script>

<svelte:head>
  {#if enabled}
    <meta name="initial-reads" />
  {/if}
</svelte:head>
