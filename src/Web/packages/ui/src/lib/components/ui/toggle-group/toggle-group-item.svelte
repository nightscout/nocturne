<script lang="ts">
  import { ToggleGroup as ToggleGroupPrimitive } from "bits-ui";
  import { getToggleGroupCtx, type ToggleGroupCtx } from "./toggle-group.svelte";
  import { cn } from "../../../utils";
  import { toggleVariants } from "../toggle/index.js";

  let {
    ref = $bindable(null),
    value = $bindable(),
    class: className,
    size,
    variant,
    ...restProps
  }: ToggleGroupPrimitive.ItemProps & Omit<ToggleGroupCtx, "spacing"> = $props();

  const ctx = getToggleGroupCtx();
  const resolvedVariant = $derived(ctx.variant || variant);
  const resolvedSize = $derived(ctx.size || size);
  const segmented = $derived(resolvedVariant === "segmented");
  const toggleVariant = $derived(resolvedVariant === "segmented" ? "default" : resolvedVariant);
  const joined = $derived(!segmented && !ctx.spacing);
</script>

<ToggleGroupPrimitive.Item
  bind:ref
  data-slot="toggle-group-item"
  data-variant={resolvedVariant}
  data-size={resolvedSize}
  data-spacing={ctx.spacing ?? 0}
  class={cn(
    toggleVariants({
      variant: toggleVariant,
      size: resolvedSize,
    }),
    "min-w-0 shrink-0 shadow-none focus:z-10 focus-visible:z-10",
    // Joined and segmented items share the group's width; spaced chips size to their labels.
    (joined || segmented) && "flex-1",
    joined &&
      "pointer-coarse:min-w-0 rounded-none first:rounded-l-md last:rounded-r-md data-[variant=outline]:border-l-0 data-[variant=outline]:first:border-l",
    segmented && [
      "min-w-fit pointer-coarse:min-w-fit text-foreground dark:text-muted-foreground hover:text-foreground hover:bg-background/60",
      // The selected item's text matches the others in light, so its chip carries a ring at 4.4:1 on the track
      // and a heavier weight; the chip's own fill is about 1.1:1.
      "data-[state=on]:bg-background data-[state=on]:font-semibold data-[state=on]:text-foreground data-[state=on]:shadow-xs data-[state=on]:ring-1 data-[state=on]:ring-muted-foreground data-[state=on]:hover:bg-background",
    ],
    className
  )}
  {value}
  {...restProps}
/>
