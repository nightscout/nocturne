<script lang="ts">
  import { cn, type WithElementRef, type WithoutChildren } from "../../../utils";
  import type { HTMLTextareaAttributes } from "svelte/elements";

  type TextareaProps = WithoutChildren<
    WithElementRef<Omit<HTMLTextareaAttributes, "wrap"> & { wrap?: "hard" | "soft" | null }>
  >;

  let {
    ref = $bindable(null),
    value = $bindable(),
    class: className,
    ...restProps
  }: TextareaProps = $props();
</script>

<textarea
  bind:this={ref}
  data-slot="textarea"
  class={cn(
    "border-input placeholder:text-muted-foreground focus-visible:border-ring focus-visible:ring-ring aria-invalid:ring-destructive/20 dark:aria-invalid:ring-destructive/40 aria-invalid:border-destructive dark:bg-input/30 field-sizing-content shadow-xs flex min-h-16 w-full rounded-md border bg-transparent px-3 py-2 text-base focus-visible:outline-hidden transition-[color,box-shadow] focus-visible:ring-[3px] disabled:cursor-not-allowed disabled:opacity-50 md:text-sm",
    className
  )}
  bind:value
  {...restProps}
></textarea>
