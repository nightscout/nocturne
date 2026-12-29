<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { tick } from "svelte";
  import { guide } from "./guide.svelte.js";
  import { open } from "./screens.js";

  let confirming = $state(false);
  let keep = $state<HTMLElement | null>(null);
  let trigger = $state<HTMLElement | null>(null);

  async function confirm() {
    confirming = true;
    await tick();
    keep?.focus();
  }

  async function cancel() {
    confirming = false;
    await tick();
    trigger?.focus();
  }

  function clear() {
    guide.clear();
    open({ kind: "front" });
  }
</script>

{#if confirming}
  <div class="max-w-prose text-sm" role="group" aria-label="Clear my plan">
    <p>
      This deletes your answers, the name, the site address and your finished steps from this
      browser. It does not change Nocturne or your devices.
    </p>
    <div class="mt-3 flex flex-wrap gap-3">
      <Button bind:ref={keep} variant="outline" size="sm" onclick={cancel}>Keep my plan</Button>
      <Button variant="ghost-destructive" size="sm" onclick={clear}>Clear my plan</Button>
    </div>
  </div>
{:else}
  <Button bind:ref={trigger} variant="subtle" size="inline" class="min-h-11" onclick={confirm}>
    Clear my plan
  </Button>
{/if}
