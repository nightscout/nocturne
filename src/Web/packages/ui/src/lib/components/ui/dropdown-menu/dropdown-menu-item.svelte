<script lang="ts">
  import { cn } from "../../../utils";
  import { DropdownMenu as DropdownMenuPrimitive } from "bits-ui";

  let {
    ref = $bindable(null),
    class: className,
    inset,
    variant = "default",
    reason,
    disabled,
    onSelect,
    children,
    ...restProps
  }: DropdownMenuPrimitive.ItemProps & {
    inset?: boolean;
    variant?: "default" | "destructive";
    /**
     * Why a disabled item is not available, shown under its label. bits-ui skips a disabled item in
     * keyboard navigation, which would hide the reason from a keyboard or screen reader user, so a
     * disabled item with a reason stays focusable: it is `aria-disabled`, is described by the
     * reason, and ignores a select.
     */
    reason?: string;
  } = $props();

  const reasonId = $props.id();
  const explained = $derived(!!disabled && !!reason);

  const itemClass = $derived(
    cn(
      "data-highlighted:bg-accent data-highlighted:text-accent-foreground data-[variant=destructive]:text-destructive data-[variant=destructive]:data-highlighted:bg-destructive/10 dark:data-[variant=destructive]:data-highlighted:bg-destructive/20 data-[variant=destructive]:data-highlighted:text-destructive data-[variant=destructive]:*:[svg]:!text-destructive [&_svg:not([class*='text-'])]:text-muted-foreground data-highlighted:outline-hidden relative flex cursor-default select-none items-center gap-2 rounded-sm px-2 py-1.5 text-sm data-[disabled]:pointer-events-none data-[inset]:pl-8 data-[disabled]:opacity-50 [&_svg:not([class*='size-'])]:size-4 [&_svg]:pointer-events-none [&_svg]:shrink-0",
      "group/menu-item data-[reason]:flex-wrap data-[reason]:gap-y-0.5 aria-disabled:not-data-highlighted:text-muted-foreground has-[>svg]:*:data-[slot=dropdown-menu-item-reason]:pl-6",
      className
    )
  );
</script>

{#snippet reasonLine()}
  <!-- Hidden from the name, which is the label; aria-describedby still reads it. -->
  <span
    id={reasonId}
    aria-hidden="true"
    data-slot="dropdown-menu-item-reason"
    class="basis-full text-xs text-muted-foreground group-data-highlighted/menu-item:text-accent-foreground"
  >
    {reason}
  </span>
{/snippet}

{#if explained}
  <DropdownMenuPrimitive.Item
    bind:ref
    data-slot="dropdown-menu-item"
    data-inset={inset}
    data-variant={variant}
    data-reason=""
    class={itemClass}
    onSelect={(event: Event) => event.preventDefault()}
    {...restProps}
  >
    {#snippet child({ props })}
      <div {...props} aria-disabled="true" aria-describedby={reasonId}>
        {@render children?.()}
        {@render reasonLine()}
      </div>
    {/snippet}
  </DropdownMenuPrimitive.Item>
{:else}
  <DropdownMenuPrimitive.Item
    bind:ref
    data-slot="dropdown-menu-item"
    data-inset={inset}
    data-variant={variant}
    data-reason={reason ? "" : undefined}
    aria-describedby={reason ? reasonId : undefined}
    class={itemClass}
    {disabled}
    {onSelect}
    {...restProps}
  >
    {@render children?.()}
    {#if reason}
      {@render reasonLine()}
    {/if}
  </DropdownMenuPrimitive.Item>
{/if}
