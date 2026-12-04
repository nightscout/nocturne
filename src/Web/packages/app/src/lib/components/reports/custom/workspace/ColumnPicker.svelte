<!--
  The figures or columns a block of figures or a table shows: the dataset's own, ticked or not, and apart from them the
  ones it shows only when named, under "More". A column that cannot be switched now is disabled, with its reason beside
  it.
-->
<script lang="ts">
  import { untrack } from "svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import type { Column, FiguresBlock, Report, TableBlock } from "./report.svelte.js";

  interface Props {
    report: Report;
    target: FiguresBlock | TableBlock;
    heading: string;
    /** The words of the list of columns shown only when named: "More figures", "More columns". */
    more: string;
  }

  let { report, target, heading, more }: Props = $props();

  const columns = $derived(report.columns(target));
  const own = $derived(columns.filter((c) => !c.onRequest));
  const named = $derived(columns.filter((c) => c.onRequest));
  const namedOn = $derived(named.filter((c) => c.on).length);
  /** Open at first when one of them is shown; then the person opens and closes it. */
  let open = $state(untrack(() => namedOn > 0));
</script>

{#snippet list(items: Column[], legend: string)}
  <fieldset class="space-y-2">
    <legend class="text-xs text-muted-foreground">{legend}</legend>
    <ul class="grid gap-x-4 gap-y-1.5">
      {#each items as column (column.field)}
        <li class="flex items-start gap-2">
          <Checkbox
            id="col-{target.key}-{column.field}"
            checked={column.on}
            disabled={column.reason !== null}
            aria-describedby={column.reason ? `col-why-${target.key}-${column.field}` : undefined}
            onCheckedChange={() => report.toggleColumn(target, column.field)}
          />
          <div>
            <Label for="col-{target.key}-{column.field}" variant="option">
              {column.label}
            </Label>
            {#if column.reason}
              <p id="col-why-{target.key}-{column.field}" class="text-xs text-muted-foreground">
                {column.reason}
              </p>
            {/if}
          </div>
        </li>
      {/each}
    </ul>
  </fieldset>
{/snippet}

<div class="space-y-3">
  {@render list(own, heading)}
  {#if named.length > 0}
    <Collapsible.Root bind:open>
      <Collapsible.Trigger>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          <Button {...props} variant="subtle" size="xs" class="group">
            <ChevronRight
              class="transition-transform group-data-[state=open]:rotate-90 motion-reduce:transition-none"
              aria-hidden="true"
            />
            {more}{namedOn > 0 ? ` (${namedOn} shown)` : ""}
          </Button>
        {/snippet}
      </Collapsible.Trigger>
      <Collapsible.Content class="pt-2">
        {@render list(named, more)}
      </Collapsible.Content>
    </Collapsible.Root>
  {/if}
</div>
