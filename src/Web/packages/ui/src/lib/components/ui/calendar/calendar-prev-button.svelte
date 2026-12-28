<script lang="ts">
  import { Calendar as CalendarPrimitive } from "bits-ui";
  import ChevronLeftIcon from "@lucide/svelte/icons/chevron-left";
  import { buttonVariants } from "../button/index.js";
  import { cn, type WithoutChild } from "../../../utils";

  let {
    ref = $bindable(null),
    class: className,
    children,
    ...restProps
  }: WithoutChild<CalendarPrimitive.PrevButtonProps> = $props();
</script>

<CalendarPrimitive.PrevButton
  bind:ref
  class={cn(
    buttonVariants({ variant: "outline", size: "icon-xs" }),
    "size-7 bg-transparent p-0 opacity-50 hover:opacity-100",
    className
  )}
  {...restProps}
>
  {#snippet child({ props })}
    <button {...props} aria-label="Previous">
      {#if children}
        {@render children()}
      {:else}
        <ChevronLeftIcon class="size-4" />
      {/if}
    </button>
  {/snippet}
</CalendarPrimitive.PrevButton>
