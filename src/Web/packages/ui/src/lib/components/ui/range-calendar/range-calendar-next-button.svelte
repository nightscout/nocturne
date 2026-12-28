<script lang="ts">
  import { RangeCalendar as RangeCalendarPrimitive } from "bits-ui";
  import ChevronRightIcon from "@lucide/svelte/icons/chevron-right";
  import { buttonVariants, type ButtonVariant } from "../button/index.js";
  import { cn, type WithoutChild } from "../../../utils";

  let {
    ref = $bindable(null),
    class: className,
    children,
    variant = "ghost",
    ...restProps
  }: WithoutChild<RangeCalendarPrimitive.NextButtonProps> & {
    variant?: ButtonVariant;
  } = $props();
</script>

<RangeCalendarPrimitive.NextButton
  bind:ref
  class={cn(
    buttonVariants({ variant, size: "icon-xs" }),
    "size-(--cell-size) bg-transparent p-0 select-none disabled:opacity-50 rtl:rotate-180",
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
</RangeCalendarPrimitive.NextButton>
