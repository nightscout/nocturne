<script lang="ts">
  import { Calendar as CalendarPrimitive } from "bits-ui";
  import ChevronRightIcon from "@lucide/svelte/icons/chevron-right";
  import { buttonVariants } from "../button/index.js";
  import { cn, type WithoutChild } from "../../../utils";

  let {
    ref = $bindable(null),
    class: className,
    children,
    ...restProps
  }: WithoutChild<CalendarPrimitive.NextButtonProps> = $props();
</script>

<CalendarPrimitive.NextButton
  bind:ref
  class={cn(
    buttonVariants({ variant: "outline", size: "icon-xs" }),
    "size-7 bg-transparent p-0 opacity-50 hover:opacity-100",
    className
  )}
  {...restProps}
>
  {#snippet child({ props })}
    <button {...props} aria-label="Next">
      {#if children}
        {@render children()}
      {:else}
        <ChevronRightIcon class="size-4" />
      {/if}
    </button>
  {/snippet}
</CalendarPrimitive.NextButton>
