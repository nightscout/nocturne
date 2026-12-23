<script lang="ts">
  import type { HTMLAttributes } from "svelte/elements";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import { cn, type WithElementRef } from "../../../utils";

  let {
    ref = $bindable(null),
    class: className,
    children,
    ...restProps
  }: WithElementRef<HTMLAttributes<HTMLElement>> = $props();
</script>

<!--
  @component
  The summary of a `<details>`, with a chevron that turns while it is open.
-->
<summary
  bind:this={ref}
  data-slot="disclosure-summary"
  class={cn(
    "flex w-fit cursor-pointer list-none items-center gap-1 rounded-sm text-sm text-muted-foreground outline-none select-none hover:text-foreground focus-visible:ring-[3px] focus-visible:ring-ring/50 [&::-webkit-details-marker]:hidden",
    className
  )}
  {...restProps}
>
  <!-- By the parent, not a `group`: an open <details> around this one must not turn it. -->
  <ChevronRight
    class="size-3.5 shrink-0 text-muted-foreground transition-transform motion-reduce:transition-none [details[open]>summary>&]:rotate-90"
    aria-hidden="true"
  />
  {@render children?.()}
</summary>
