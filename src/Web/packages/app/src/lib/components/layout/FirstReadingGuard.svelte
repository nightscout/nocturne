<!--
@component
Dates the reading in the server's HTML, so the script in app.html can hide it (`.first-reading`,
app.css) once the document is no longer new: a restored tab can show one from its cache, and a page
whose scripts do not arrive never ages its reading, so until the page hydrates the reading would
stand as the current one with the age it had then. A viewer's clock that is wrong by more than the
script's limit hides it too.
-->
<script lang="ts">
  import { onMount } from "svelte";
  import type { FirstReading } from "#lib/stores/first-reading.js";

  let { reading }: { reading: FirstReading | null | undefined } = $props();

  // From here on the page ages the reading itself.
  onMount(() => {
    delete document.documentElement.dataset.oldDocument;
  });
</script>

<svelte:head>
  {#if reading}
    <meta name="reading-served-at" content={String(reading.servedAt)} />
  {/if}
</svelte:head>
