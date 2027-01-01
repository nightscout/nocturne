<script lang="ts">
  import type { Snippet } from "svelte";
  import { Tabs as TabsPrimitive } from "bits-ui";
  import { cn } from "../../../utils";

  let {
    ref = $bindable(null),
    class: className,
    indicator,
    tabindex,
    children,
    ...restProps
  }: Omit<TabsPrimitive.TriggerProps, "tabindex"> & {
    /**
     * Decoration drawn inside the trigger, positioned against it; told whether this tab is
     * selected.
     */
    indicator?: Snippet<[{ active: boolean }]>;
    /**
     * Wins over the roving tabindex bits-ui gives. With no tab selected bits-ui puts every tab in
     * the tab order, so a list that can have none selected passes 0 to one tab and -1 to the rest.
     */
    tabindex?: number;
  } = $props();

  const triggerClass = $derived(
    cn(
      "group-data-[variant=row]/tabs-list:flex-none group-data-[variant=row]/tabs-list:whitespace-nowrap",
      "group-data-[variant=tiles]/tabs-list:flex-col group-data-[variant=tiles]/tabs-list:gap-1 group-data-[variant=tiles]/tabs-list:rounded-lg group-data-[variant=tiles]/tabs-list:p-3 group-data-[variant=tiles]/tabs-list:data-[state=active]:border-primary/30 group-data-[variant=tiles]/tabs-list:data-[state=active]:bg-primary/10 group-data-[variant=tiles]/tabs-list:data-[state=active]:text-primary dark:group-data-[variant=tiles]/tabs-list:data-[state=active]:border-primary/30 dark:group-data-[variant=tiles]/tabs-list:data-[state=active]:bg-primary/10 dark:group-data-[variant=tiles]/tabs-list:data-[state=active]:text-primary",
      "group-data-[variant=strip]/tabs-list:flex-[1_1_var(--strip-cell,15rem)] group-data-[variant=strip]/tabs-list:flex-col group-data-[variant=strip]/tabs-list:items-stretch group-data-[variant=strip]/tabs-list:justify-start group-data-[variant=strip]/tabs-list:gap-2 group-data-[variant=strip]/tabs-list:rounded-none group-data-[variant=strip]/tabs-list:border-0 group-data-[variant=strip]/tabs-list:border-t-3 group-data-[variant=strip]/tabs-list:border-r group-data-[variant=strip]/tabs-list:border-b group-data-[variant=strip]/tabs-list:border-border group-data-[variant=strip]/tabs-list:border-t-transparent forced-colors:group-data-[variant=strip]/tabs-list:data-[state=inactive]:border-t forced-colors:group-data-[variant=strip]/tabs-list:data-[state=inactive]:pt-4 group-data-[variant=strip]/tabs-list:bg-card group-data-[variant=strip]/tabs-list:px-4 group-data-[variant=strip]/tabs-list:py-3.5 group-data-[variant=strip]/tabs-list:text-left group-data-[variant=strip]/tabs-list:font-normal group-data-[variant=strip]/tabs-list:text-foreground group-data-[variant=strip]/tabs-list:transition-colors group-data-[variant=strip]/tabs-list:hover:bg-accent/50 group-data-[variant=strip]/tabs-list:focus-visible:ring-inset forced-colors:group-data-[variant=strip]/tabs-list:focus-visible:-outline-offset-6 group-data-[variant=strip]/tabs-list:data-[state=active]:border-t-primary group-data-[variant=strip]/tabs-list:data-[state=active]:bg-muted/60 group-data-[variant=strip]/tabs-list:data-[state=active]:shadow-none dark:group-data-[variant=strip]/tabs-list:text-foreground dark:group-data-[variant=strip]/tabs-list:data-[state=active]:border-border dark:group-data-[variant=strip]/tabs-list:data-[state=active]:border-t-primary dark:group-data-[variant=strip]/tabs-list:data-[state=active]:bg-muted/60",
      "data-[state=active]:system-mark data-[state=active]:bg-background dark:data-[state=active]:text-foreground focus-visible:border-ring focus-visible:ring-ring focus-visible:outline-ring dark:data-[state=active]:border-input dark:data-[state=active]:bg-input/30 text-foreground dark:text-muted-foreground relative inline-flex min-w-0 flex-1 items-center justify-center gap-1.5 wrap-anywhere rounded-md border border-transparent px-2 py-1 text-sm font-medium transition-[color,box-shadow] focus-visible:outline-1 forced-colors:focus-visible:outline-2 forced-colors:focus-visible:-outline-offset-4 focus-visible:ring-[3px] disabled:pointer-events-none disabled:opacity-50 data-[state=active]:shadow-sm [&_svg:not([class*='size-'])]:size-4 [&_svg]:pointer-events-none [&_svg]:shrink-0",
      className
    )
  );
</script>

<!-- Only an indicator or a tabindex takes over rendering, so a caller's own `child` snippet still reaches bits-ui. -->
{#if indicator || tabindex !== undefined}
  <TabsPrimitive.Trigger bind:ref data-slot="tabs-trigger" class={triggerClass} {...restProps}>
    {#snippet child({ props })}
      <button {...props} {...tabindex === undefined ? {} : { tabindex }}>
        {@render children?.()}
        {@render indicator?.({ active: props["data-state"] === "active" })}
      </button>
    {/snippet}
  </TabsPrimitive.Trigger>
{:else}
  <TabsPrimitive.Trigger
    bind:ref
    data-slot="tabs-trigger"
    class={triggerClass}
    {children}
    {...restProps}
  />
{/if}
