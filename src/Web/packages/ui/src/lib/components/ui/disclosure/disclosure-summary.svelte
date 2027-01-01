<script lang="ts" module>
  import { tv, type VariantProps } from "tailwind-variants";

  const disclosureSummaryVariants = tv({
    base: "flex cursor-pointer list-none items-center focus-visible:outline-hidden focus-visible:ring-[3px] focus-visible:ring-ring [&::-webkit-details-marker]:hidden",
    variants: {
      variant: {
        inline: "w-fit gap-1 rounded-sm text-muted-foreground select-none hover:text-foreground",
        /** The whole width of its `<details>`, as the head of a table or a list entry. */
        row: "gap-3 px-3 py-2 text-foreground hover:bg-muted/50 focus-visible:-outline-offset-2 focus-visible:ring-inset",
      },
      size: { sm: "text-sm", xs: "text-xs" },
    },
    defaultVariants: { variant: "inline", size: "sm" },
  });

  type Variants = VariantProps<typeof disclosureSummaryVariants>;
</script>

<script lang="ts">
  import type { HTMLAttributes } from "svelte/elements";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import { cn, type WithElementRef } from "../../../utils";

  let {
    ref = $bindable(null),
    variant,
    size,
    class: className,
    children,
    ...restProps
  }: WithElementRef<HTMLAttributes<HTMLElement>> & Variants = $props();
</script>

<!--
  @component
  The summary of a `<details>`, with a chevron that turns while it is open.
-->
<summary
  bind:this={ref}
  data-slot="disclosure-summary"
  class={cn(disclosureSummaryVariants({ variant, size }), className)}
  {...restProps}
>
  <!-- By the parent, not a `group`: an open <details> around this one must not turn it. -->
  <ChevronRight
    class="size-3.5 shrink-0 text-muted-foreground transition-transform print:hidden motion-reduce:transition-none [details[open]>summary>&]:rotate-90"
    aria-hidden="true"
  />
  {@render children?.()}
</summary>
