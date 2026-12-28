<script lang="ts">
  import { RangeCalendar as RangeCalendarPrimitive } from "bits-ui";
  import ChevronLeftIcon from "@lucide/svelte/icons/chevron-left";
  import { buttonVariants, type ButtonVariant } from "../button/index.js";
  import { cn, type WithoutChild } from "../../../utils";

  let {
    ref = $bindable(null),
    class: className,
    children,
    variant = "ghost",
    ...restProps
  }: WithoutChild<RangeCalendarPrimitive.PrevButtonProps> & {
    variant?: ButtonVariant;
  } = $props();
</script>

<RangeCalendarPrimitive.PrevButton
  bind:ref
  class={cn(
    buttonVariants({ variant, size: "icon-xs" }),
    "size-(--cell-size) bg-transparent p-0 select-none disabled:opacity-50 rtl:rotate-180",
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
</RangeCalendarPrimitive.PrevButton>
