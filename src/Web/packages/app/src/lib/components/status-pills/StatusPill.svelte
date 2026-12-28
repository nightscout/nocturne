<script lang="ts">
  import * as Popover from "#lib/components/ui/popover/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import type { AlertLevel, PillInfoItem } from "#lib/types/status-pills.js";
  import { cn } from "#lib/utils/index.js";
  import { SEVERITY_STYLES } from "#lib/utils/severity-style.js";
  import type { Icon } from "@lucide/svelte";
  import PlusCircle from "@lucide/svelte/icons/circle-plus";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import History from "@lucide/svelte/icons/history";

  interface StatusPillProps {
    /** Display value shown in the pill */
    value: string;
    /** Label for the pill; none when the value says it all */
    label?: string;
    /** Icon shown after the label */
    labelIcon?: typeof Icon;
    /** Array of info items for popover */
    info?: PillInfoItem[];
    /** Alert level for styling */
    level?: AlertLevel;
    /** Whether the data is stale/outdated */
    isStale?: boolean;
    /** Additional CSS classes */
    class?: string;
    /** Whether to show the popover on click */
    showPopover?: boolean;
    /** Label for the action button in popover */
    actionLabel?: string;
    /** Callback for the action button */
    onAction?: () => void;
  }

  let {
    value,
    label,
    labelIcon: LabelIcon,
    info = [],
    level = "none",
    isStale = false,
    class: className,
    showPopover = true,
    actionLabel,
    onAction,
  }: StatusPillProps = $props();

  // eslint-disable-next-line shadcn/require-static-classes -- this is the status item itself, and PopoverTrigger renders unstyled.
  const pillClasses = $derived(
    cn(
      "inline-flex flex-col items-start rounded-md px-3 py-1 text-left whitespace-nowrap transition-colors cursor-pointer select-none hover:bg-accent/50",
      isStale && "opacity-60",
      className
    )
  );

  // Severity is urgency, read as text; warn and urgent also carry an icon so the level is never colour alone.
  const labelClasses = "text-xs text-muted-foreground";
  let popoverOpen = $state(false);
</script>

{#snippet item()}
  {#if label}
    <span class="{labelClasses} inline-flex items-center gap-1" data-pill-label>
      {label}{#if LabelIcon}<LabelIcon class="size-3" aria-hidden="true" />{/if}
    </span>
  {/if}
  <span
    class="flex items-center gap-1 text-sm font-medium tabular-nums {SEVERITY_STYLES[level].text}"
    data-pill-value
  >
    {#if level === "warn" || level === "urgent"}
      <TriangleAlert class="size-3.5" aria-hidden="true" />
      <span class="sr-only">{level === "urgent" ? "Urgent:" : "Warning:"}</span>
    {/if}
    {value}
    {#if isStale}
      <History class="size-3 text-muted-foreground" aria-hidden="true" />
      <span class="sr-only">(not current)</span>
    {/if}
  </span>
{/snippet}

{#if showPopover && info.length > 0}
  <Popover.Root bind:open={popoverOpen}>
    <Popover.Trigger class={pillClasses} data-pill>
      {@render item()}
    </Popover.Trigger>
    <Popover.Content class="w-80 p-0" align="center" side="bottom">
      <div class="px-4 py-3 border-b border-border">
        <h4 class="flex items-center gap-1 font-semibold text-sm">
          {label}{#if LabelIcon}<LabelIcon class="size-3.5" aria-hidden="true" />{/if}
        </h4>
        <p class="text-xs text-muted-foreground">{value}</p>
      </div>
      <div class="px-4 py-3 space-y-2 max-h-80 overflow-y-auto">
        {#each info as item, i (i)}
          {#if item.label === "------------"}
            <hr class="border-border my-2" />
          {:else}
            <div class="flex justify-between items-start gap-2 text-sm">
              <span class="text-muted-foreground shrink-0">{item.label}</span>
              <span
                class={cn(
                  "text-right font-medium wrap-break-word",
                  item.tone === "destructive" && "text-destructive"
                )}
              >
                <!-- eslint-disable-next-line svelte/no-useless-mustaches -- Svelte trims a bare space at the end of a block. -->
                {#if item.lead}<b>{item.lead}</b>{" "}{/if}{#if item.href}
                  <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- PillInfoItem.href is already resolved -->
                  <a href={item.href} class="underline underline-offset-4">{item.value}</a>
                {:else}
                  {item.value}
                {/if}
              </span>
            </div>
          {/if}
        {/each}
      </div>
      {#if actionLabel && onAction}
        <div class="p-2 border-t border-border">
          <Button
            variant="ghost"
            size="sm"
            class="w-full justify-start"
            onclick={() => {
              onAction();
              popoverOpen = false;
            }}
          >
            <PlusCircle class="h-4 w-4" />
            {actionLabel}
          </Button>
        </div>
      {/if}
    </Popover.Content>
  </Popover.Root>
{:else}
  <div class={pillClasses} data-pill>
    {@render item()}
  </div>
{/if}
