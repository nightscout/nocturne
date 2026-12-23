<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Popover from "#lib/components/ui/popover/index.js";
  import Plus from "@lucide/svelte/icons/plus";
  import { elementGroupName, elementName } from "#lib/clock-builder/labels.svelte.js";
  import { ELEMENT_GROUPS, type ClockElementType } from "#lib/clock-builder/index.js";
  import type { ClockPartAccessDto } from "#lib/api/index.js";
  import {
    canAdd,
    missingScopeFor,
    missingScopeReason,
  } from "#lib/components/clock/clock-face-data.svelte.js";

  interface Props {
    position: "top" | "bottom";
    open: boolean;
    /**
     * What the caller may add, undefined until it is read. An element the caller cannot add is
     * disabled with the reason; every element is disabled until it is read.
     */
    parts: ClockPartAccessDto[] | undefined;
    /** Whether the chart settings a new chart starts from are read; a chart is disabled until then. */
    chartOptionsReady: boolean;
    chartOptionsFailed: boolean;
    onOpenChange: (open: boolean) => void;
    onAddElement: (type: ClockElementType, position: "top" | "bottom") => void;
  }

  let {
    position,
    open,
    parts,
    chartOptionsReady,
    chartOptionsFailed,
    onOpenChange,
    onAddElement,
  }: Props = $props();

  /** The page moves focus to the element it adds, so the closing menu does not take it back. */
  let added = false;

  function add(type: ClockElementType) {
    added = true;
    onAddElement(type, position);
  }

  const chartReason = $derived(
    chartOptionsReady
      ? null
      : chartOptionsFailed
        ? "The chart settings could not be loaded."
        : "The chart settings are loading."
  );

  function addable(type: ClockElementType): boolean {
    return canAdd(parts, type) && (type !== "chart" || chartOptionsReady);
  }

  /** The group's unavailable elements, by the reason they are unavailable. */
  function unavailable(types: ClockElementType[]): { reason: string; names: string }[] {
    if (parts === undefined) return [];
    const known = parts;
    const missing = types
      .map((type) => ({ type, scope: missingScopeFor(known, type) }))
      .filter((m): m is { type: ClockElementType; scope: string } => m.scope !== null);
    const scopes = missing.map((m) => m.scope).filter((scope, i, all) => all.indexOf(scope) === i);
    const chart =
      chartReason !== null && types.includes("chart") && canAdd(known, "chart")
        ? [{ reason: chartReason, names: elementName("chart") }]
        : [];
    return [
      ...scopes.map((scope) => ({
        reason: missingScopeReason(scope),
        names: missing
          .filter((m) => m.scope === scope)
          .map((m) => elementName(m.type))
          .join(", "),
      })),
      ...chart,
    ];
  }
</script>

<Popover.Root {open} {onOpenChange}>
  <Popover.Trigger>
    {#snippet child({ props }: { props: Record<string, unknown> })}
      <!-- eslint-disable-next-line no-restricted-syntax -- add bar drawn on the clock canvas -->
      <button
        {...props}
        type="button"
        aria-label={
          position === "top" ? "Add an element to the first row" : "Add an element to the last row"
        }
        data-add-element={position}
        class="flex h-8 w-full items-center justify-center rounded-lg border border-dashed border-white/20 text-white/30 transition-colors hover:border-white/40 hover:text-white/50"
      >
        <Plus class="size-4" />
      </button>
    {/snippet}
  </Popover.Trigger>
  <Popover.Content
    class="w-64"
    side={position === "top" ? "bottom" : "top"}
    align="center"
    onCloseAutoFocus={(e) => {
      if (added) e.preventDefault();
      added = false;
    }}
  >
    <div class="space-y-3">
      <h4 class="font-medium">Add element</h4>
      {#each ELEMENT_GROUPS as group (group.id)}
        <div>
          <p class="mb-1 text-xs font-medium text-muted-foreground">
            {elementGroupName(group.id)}
          </p>
          <div class="flex flex-wrap gap-1">
            {#each group.types as type (type)}
              <Button
                variant="outline"
                size="xs"
                disabled={!addable(type)}
                onclick={() => add(type)}
              >
                {elementName(type)}
              </Button>
            {/each}
          </div>
          {#each unavailable(group.types) as { reason, names } (reason)}
            <p class="mt-1 text-xs text-muted-foreground">{names}: {reason}</p>
          {/each}
        </div>
      {/each}
    </div>
  </Popover.Content>
</Popover.Root>
