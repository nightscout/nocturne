<script lang="ts">
  import type { WithElementRef } from "../../../utils";
  import type { HTMLAttributes } from "svelte/elements";

  let {
    ref = $bindable(null),
    class: className,
    children,
    ...restProps
  }: WithElementRef<HTMLAttributes<HTMLElement>> = $props();
</script>

<nav
  bind:this={ref}
  data-slot="breadcrumb"
  class={className}
  aria-label="Breadcrumb"
  {...restProps}
>
  {@render children?.()}
</nav>
