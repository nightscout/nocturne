<script lang="ts">
  import { cn } from "../../../utils";
  import type { HTMLAttributes } from "svelte/elements";

  let {
    ref = $bindable(null),
    class: className,
    children,
    ...restProps
  }: HTMLAttributes<HTMLDivElement> & {
    ref?: HTMLDivElement | null;
  } = $props();
</script>

<div bind:this={ref} class={cn("flex flex-col gap-2", className)} {...restProps}>
  {@render children?.()}
</div>
