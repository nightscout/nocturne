<script lang="ts">
  import CircleDashed from "@lucide/svelte/icons/circle-dashed";

  interface Props {
    /** Hides the words visually where they do not fit; the icon stays and a screen reader still reads them. */
    iconOnly?: boolean;
  }

  const { iconOnly = false }: Props = $props();
</script>

<span
  class="relative inline-flex shrink-0 items-center gap-1 text-xs text-muted-foreground"
  data-testid="review-limited"
  title={iconOnly ? "Limited data" : undefined}
>
  <CircleDashed class="size-3.5" aria-hidden="true" />
  <span class={iconOnly ? "sr-only" : ""}>Limited data</span>
</span>
