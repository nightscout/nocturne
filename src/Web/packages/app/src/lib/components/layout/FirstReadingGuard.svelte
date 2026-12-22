<!--
@component
Dates the reading in the server's HTML, so the script in app.html can hide it (`.first-reading`,
app.css) in a document the browser did not just receive: a restored tab or a back navigation can
show one from its cache, and until the page hydrates its reading would stand as the current one with
the age it had then. A viewer's clock that is wrong by more than the script's limit hides it too.
-->
<script lang="ts">
  import type { FirstReading } from "#lib/stores/first-reading.js";

  let { reading }: { reading: FirstReading | null | undefined } = $props();
</script>

<svelte:head>
  {#if reading}
    <meta name="reading-served-at" content={String(reading.servedAt)} />
  {/if}
</svelte:head>
