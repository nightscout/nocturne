<script lang="ts">
  import { cn } from "../../../utils";
  import { DropdownMenu as DropdownMenuPrimitive } from "bits-ui";

  let {
    ref = $bindable(null),
    class: className,
    inset,
    variant = "default",
    reason,
    children,
    ...restProps
  }: DropdownMenuPrimitive.ItemProps & {
    inset?: boolean;
    variant?: "default" | "destructive";
    /**
     * Why a disabled item is not available, shown under its label. An item with a reason stays at full opacity
     * with its label muted, so the reason is readable.
     */
    reason?: string;
  } = $props();
</script>

<DropdownMenuPrimitive.Item
  bind:ref
  data-slot="dropdown-menu-item"
  data-inset={inset}
  data-variant={variant}
  data-reason={reason ? "" : undefined}
  class={cn(
    "data-highlighted:bg-accent data-highlighted:text-accent-foreground data-[variant=destructive]:text-destructive data-[variant=destructive]:data-highlighted:bg-destructive/10 dark:data-[variant=destructive]:data-highlighted:bg-destructive/20 data-[variant=destructive]:data-highlighted:text-destructive data-[variant=destructive]:*:[svg]:!text-destructive [&_svg:not([class*='text-'])]:text-muted-foreground outline-hidden relative flex cursor-default select-none items-center gap-2 rounded-sm px-2 py-1.5 text-sm data-[disabled]:pointer-events-none data-[inset]:pl-8 data-[disabled]:opacity-50 [&_svg:not([class*='size-'])]:size-4 [&_svg]:pointer-events-none [&_svg]:shrink-0",
    "data-[reason]:flex-wrap data-[reason]:gap-y-0.5 data-[reason]:data-[disabled]:text-muted-foreground data-[reason]:data-[disabled]:opacity-100 has-[>svg]:*:data-[slot=dropdown-menu-item-reason]:pl-6",
    className
  )}
  {...restProps}
>
  {@render children?.()}
  {#if reason}
    <span data-slot="dropdown-menu-item-reason" class="basis-full text-xs text-muted-foreground">{reason}</span>
  {/if}
</DropdownMenuPrimitive.Item>
