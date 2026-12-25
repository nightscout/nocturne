<script lang="ts" module>
  export type TabsListVariant = "tabs" | "row" | "wrap" | "tiles" | "strip";

  const bar = "bg-muted text-muted-foreground rounded-lg p-[3px]";

  const variantClass: Record<TabsListVariant, string> = {
    tabs: `inline-flex w-fit items-center ${bar}`,
    row: `flex w-max max-w-full items-center justify-start overflow-x-auto ${bar}`,
    wrap: `grid w-full grid-cols-[repeat(auto-fit,minmax(7.5rem,1fr))] gap-y-0.5 ${bar}`,
    tiles: "grid w-full grid-cols-[repeat(auto-fit,minmax(4.5rem,1fr))] gap-2",
    // One pixel wider and taller than its box, so a clipping parent hides the rules at the right and bottom edges.
    strip: "bg-card text-foreground -mb-px flex w-[calc(100%+1px)] flex-wrap items-stretch",
  };
</script>

<script lang="ts">
  import { Tabs as TabsPrimitive } from "bits-ui";
  import { cn } from "../../../utils";

  let {
    ref = $bindable(null),
    class: className,
    variant = "tabs",
    ...restProps
  }: TabsPrimitive.ListProps & {
    /**
     * "tabs" is one row at the width of its triggers. "row" is one row of triggers at the width of
     * their labels, which never wrap: a row wider than its container scrolls sideways, so a caller
     * that cannot let it scroll measures `scrollWidth` against `clientWidth` and shows something
     * narrower. "wrap" fills its container and wraps triggers that do not fit into rows of equal
     * width; "tiles" does the same with separate tiles, each an icon over its label. "strip" is a
     * flush row of ruled cells, each a block of content with a rule along its top when selected,
     * for the inside of a card that clips it. Cells that do not fit wrap, and the cells of each row
     * fill it; a caller that wants fewer cells in a row than fit sets `--strip-cell`, a cell's
     * least width, 15rem without it. An auto-fit grid needs a definite width, so only the filling
     * variants can wrap.
     */
    variant?: TabsListVariant;
  } = $props();
</script>

<TabsPrimitive.List
  bind:ref
  data-slot="tabs-list"
  data-variant={variant}
  class={cn("group/tabs-list justify-center", variantClass[variant], className)}
  {...restProps}
/>
