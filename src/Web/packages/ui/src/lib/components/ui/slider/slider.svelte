<script lang="ts">
  import { Slider as SliderPrimitive } from "bits-ui";
  import { cn, type WithoutChildrenOrChild } from "../../../utils";

  let {
    ref = $bindable(null),
    value = $bindable(),
    orientation = "horizontal",
    class: className,
    thumbLabels,
    thumbValueText,
    ...restProps
  }: WithoutChildrenOrChild<SliderPrimitive.RootProps> & {
    /** Each thumb's accessible name, e.g. "Start" and "End" of a range, by thumb. */
    thumbLabels?: string[];
    /** Each thumb's value as a screen reader says it, e.g. a clock time. */
    thumbValueText?: (value: number, thumb: number) => string;
  } = $props();

  function thumbValue(thumb: number): number | undefined {
    return Array.isArray(value) ? value[thumb] : typeof value === "number" ? value : undefined;
  }
</script>

<!-- eslint-disable @typescript-eslint/consistent-type-assertions -- bits-ui types value as a union keyed by `type`, which destructuring for $bindable splits apart -->
<SliderPrimitive.Root
  bind:value={value as never}
  bind:ref
  data-slot="slider"
  {orientation}
  class={cn(
    "relative flex w-full touch-none select-none items-center data-[orientation=vertical]:h-full data-[orientation=vertical]:min-h-44 data-[orientation=vertical]:w-auto data-[orientation=vertical]:flex-col data-[disabled]:opacity-50",
    className
  )}
  {...restProps}
>
  {#snippet children({ thumbs })}
    <span
      data-orientation={orientation}
      data-slot="slider-track"
      class={cn(
        "bg-muted forced-colors:border relative grow overflow-hidden rounded-full data-[orientation=horizontal]:h-1.5 data-[orientation=vertical]:h-full data-[orientation=horizontal]:w-full data-[orientation=vertical]:w-1.5"
      )}
    >
      <SliderPrimitive.Range
        data-slot="slider-range"
        class={cn(
          "bg-primary forced-colors:bg-system-text absolute data-[orientation=horizontal]:h-full data-[orientation=vertical]:w-full"
        )}
      />
    </span>
    {#each thumbs as thumb (thumb)}
      <SliderPrimitive.Thumb
        data-slot="slider-thumb"
        index={thumb}
        aria-label={thumbLabels?.[thumb]}
        aria-valuetext={
          thumbValueText && thumbValue(thumb) !== undefined
            ? thumbValueText(thumbValue(thumb)!, thumb)
            : undefined
        }
        class="border-primary bg-background ring-ring focus-visible:outline-hidden block size-4 shrink-0 rounded-full border shadow-sm transition-[color,box-shadow] hover:ring-4 focus-visible:ring-4 disabled:pointer-events-none disabled:opacity-50"
      />
    {/each}
  {/snippet}
</SliderPrimitive.Root>
<!-- eslint-enable @typescript-eslint/consistent-type-assertions -->
