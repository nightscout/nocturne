<!-- A long page with the alert bar at its top, below chrome that is `chrome` pixels high. -->
<script lang="ts">
  import AlertBanner from "./AlertBanner.svelte";

  interface Props {
    chrome?: number;
    above?: number;
    /** The chrome is a header that slides. */
    slides?: boolean;
    rest?: number;
  }

  const { chrome = 0, above = 0, slides = false, rest = 3000 }: Props = $props();
</script>

<div
  class="flex flex-col bg-background text-foreground [--app-alert-top:var(--chrome)]"
  style:--chrome="{chrome}px"
>
  <div class="h-(--above) shrink-0" style:--above="{above}px"></div>
  <AlertBanner belowHeader={slides} />
  <main class="relative h-(--rest) shrink-0" style:--rest="{rest}px">
    <button class="absolute top-[200px]" data-testid="before">Before</button>
    <button class="absolute top-[1200px]" data-testid="control">Control</button>
  </main>
</div>
