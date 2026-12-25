<!--
@component
Dates the values in the server's HTML (the reading, the status pills, the statistics), so the script
in app.html can hide them (`.first-reading`, app.css) once the document is no longer new: a restored
tab can show one from its cache, and a page whose scripts do not arrive never ages its values, so
until the page hydrates they would stand as current. A viewer's clock that is wrong by more than the
script's limit hides them too.
-->
<script lang="ts">
  import { onMount } from "svelte";

  let { servedAt }: { servedAt: number | null | undefined } = $props();

  // From here on the page ages the values itself.
  onMount(() => {
    delete document.documentElement.dataset.oldDocument;
  });
</script>

<svelte:head>
  {#if servedAt}
    <meta name="served-at" content={String(servedAt)} />
  {/if}
</svelte:head>
