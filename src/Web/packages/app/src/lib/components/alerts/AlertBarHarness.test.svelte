<!-- A long page with the alert bar at its top, below chrome that is `chrome` pixels high. -->
<script lang="ts">
  import AlertBanner from "./AlertBanner.svelte";

  const { chrome = 0, above = 0 }: { chrome?: number; above?: number } = $props();
</script>

<div
  class="flex flex-col bg-background text-foreground [--app-alert-top:var(--chrome)]"
  style:--chrome="{chrome}px"
>
  <div class="h-(--above) shrink-0" style:--above="{above}px"></div>
  <AlertBanner />
  <main class="relative h-[3000px] shrink-0">
    <button class="absolute top-[200px]" data-testid="before">Before</button>
    <button class="absolute top-[1200px]" data-testid="control">Control</button>
  </main>
</div>
