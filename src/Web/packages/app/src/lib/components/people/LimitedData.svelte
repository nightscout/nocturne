<script lang="ts">
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import CircleDashed from "@lucide/svelte/icons/circle-dashed";

  interface Props {
    /**
     * Hides the words visually where they do not fit: the icon stays, a screen reader still reads
     * them, and a tooltip shows them.
     */
    iconOnly?: boolean;
  }

  const { iconOnly = false }: Props = $props();
</script>

{#snippet mark(props: Record<string, unknown> = {})}
  <span
    {...props}
    class="relative inline-flex shrink-0 items-center gap-1 text-xs text-muted-foreground"
    data-testid="review-limited"
  >
    <CircleDashed class="size-3.5" aria-hidden="true" />
    <span class={iconOnly ? "sr-only" : ""}>Limited data</span>
  </span>
{/snippet}

{#if iconOnly}
  <Tooltip.Root>
    <Tooltip.Trigger tabindex={-1}>
      {#snippet child({ props })}
        {@render mark(props)}
      {/snippet}
    </Tooltip.Trigger>
    <Tooltip.Content data-testid="review-limited-tooltip">Limited data</Tooltip.Content>
  </Tooltip.Root>
{:else}
  {@render mark()}
{/if}
