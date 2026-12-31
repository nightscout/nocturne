<script lang="ts">
  import { PLAUSIBLE_ENABLED } from "#lib/analytics.js";
  import CountChoice from "#lib/components/CountChoice.svelte";
  import { guide } from "./guide.svelte.js";
</script>

{#if PLAUSIBLE_ENABLED}
  <details class="text-sm noscript:hidden">
    <summary
      class="w-fit cursor-pointer rounded-sm py-2 text-muted-foreground hover:text-foreground"
    >
      What this site counts
    </summary>
    <div class="mt-2 max-w-prose">
      <CountChoice onchoose={(on) => (on ? guide.countOn() : guide.forgetTimes())} />
    </div>
  </details>
{/if}
