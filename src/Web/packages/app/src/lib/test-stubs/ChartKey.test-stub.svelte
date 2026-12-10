<script lang="ts">
  import type { Snippet } from "svelte";

  // Renders a report chart's key and nothing else, for a page whose chart is not under test.
  let { key }: { key?: Snippet; [prop: string]: unknown } = $props();
</script>

{@render key?.()}
