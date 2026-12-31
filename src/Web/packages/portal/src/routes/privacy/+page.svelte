<script lang="ts">
  import { PLAUSIBLE_ENABLED } from "#lib/analytics.js";
  import CountChoice from "#lib/components/CountChoice.svelte";
</script>

<div class="container mx-auto max-w-2xl px-4 py-12 lg:py-20">
  <h1 class="text-3xl font-bold tracking-tight">What this site counts</h1>
  <p class="mt-4 text-lead text-muted-foreground">
    This page is about this website only, and not about a Nocturne site with your data.
  </p>
  <div class="mt-8">
    {#if PLAUSIBLE_ENABLED}
      <div class="noscript:hidden"><CountChoice /></div>
      <noscript>
        <p>Your browser has JavaScript turned off, so this site counts nothing.</p>
      </noscript>
    {:else}
      <p>This copy of the website counts nothing.</p>
    {/if}
  </div>
</div>
