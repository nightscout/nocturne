<script lang="ts">
  import type { Snippet } from "svelte";
  import { Button } from "#lib/components/ui/button/index.js";

  // A report chart for a page whose chart is not under test: its key, and while the page offers a
  // brush, two buttons that move it as dragging its handles would.
  let {
    from,
    to,
    key,
    onSelectionChange,
  }: {
    from: Date;
    to: Date;
    key?: Snippet;
    onSelectionChange?: (domain: [Date, Date] | null) => void;
    [prop: string]: unknown;
  } = $props();

  const hour = 60 * 60_000;
</script>

{@render key?.()}
{#if onSelectionChange}
  <Button
    data-testid="brush-two-to-three"
    onclick={() =>
      onSelectionChange([
        new Date(from.getTime() + 2 * hour),
        new Date(from.getTime() + 3 * hour),
      ])}
  >
    Stub: brush 2 to 3
  </Button>
  <Button
    data-testid="brush-to-day-end"
    onclick={() => onSelectionChange([new Date(from.getTime() + 2 * hour), to])}
  >
    Stub: brush 2 to end
  </Button>
{/if}
