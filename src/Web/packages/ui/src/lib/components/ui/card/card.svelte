<script lang="ts">
  import type { HTMLAttributes } from "svelte/elements";
  import { cn, type WithElementRef } from "../../../utils";
  import { cardVariants, type CardJoins, type CardSize, type CardVariant } from "./index.js";

  let {
    ref = $bindable(null),
    class: className,
    variant = "default",
    size = "default",
    interactive = false,
    bareWhenNarrow = false,
    joins,
    children,
    ...restProps
  }: WithElementRef<HTMLAttributes<HTMLDivElement>> & {
    variant?: CardVariant;
    size?: CardSize;
    interactive?: boolean;
    bareWhenNarrow?: boolean;
    joins?: CardJoins;
  } = $props();
</script>

<div
  bind:this={ref}
  data-slot="card"
  class={cn(cardVariants({ variant, size, interactive, bareWhenNarrow, joins }), className)}
  {...restProps}
>
  {@render children?.()}
</div>
