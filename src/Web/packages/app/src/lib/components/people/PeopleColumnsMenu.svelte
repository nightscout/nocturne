<!--
  The columns the table shows after the person, for the lens shown. The menu stays open while columns are switched,
  and the last column shown cannot be switched off, since the table shows one or more.
-->
<script lang="ts">
  import type { PeopleColumn, TenantReviewThresholds } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import Columns3 from "@lucide/svelte/icons/columns-3";
  import { columnName } from "./people-column-text.svelte.js";
  import { DEFAULT_COLUMNS, LENS_COLUMNS, isDefaultColumns, withColumn } from "./people-columns.js";
  import type { Lens } from "./review-lens.js";

  interface Props {
    lens: Lens;
    /** The columns shown, of `lens`. */
    columns: readonly PeopleColumn[];
    onChange: (columns: PeopleColumn[]) => void;
    /** The review's band edges, which name the band columns. */
    thresholds?: TenantReviewThresholds;
  }

  const { lens, columns, onChange, thresholds }: Props = $props();

  const onlyOne = $derived(columns.length === 1);
  const isDefault = $derived(isDefaultColumns(lens, columns));
</script>

<DropdownMenu.Root>
  <DropdownMenu.Trigger>
    {#snippet child({ props }: { props: Record<string, unknown> })}
      <Button {...props} variant="outline" size="sm" data-testid="people-columns-menu">
        <Columns3 aria-hidden="true" />
        Columns
        <ChevronDown aria-hidden="true" />
      </Button>
    {/snippet}
  </DropdownMenu.Trigger>
  <DropdownMenu.Content align="end" class="w-72">
    <DropdownMenu.Group>
      <DropdownMenu.GroupHeading>
        {lens === "review" ? "Review columns" : "Now columns"}
      </DropdownMenu.GroupHeading>
      {#each LENS_COLUMNS[lens] as column (column)}
        {@const shown = columns.includes(column)}
        <DropdownMenu.CheckboxItem
          checked={shown}
          disabled={shown && onlyOne}
          closeOnSelect={false}
          onCheckedChange={(checked: boolean) =>
            onChange(withColumn(lens, columns, column, checked))
          }
        >
          {columnName(column, thresholds)}
        </DropdownMenu.CheckboxItem>
      {/each}
    </DropdownMenu.Group>
    {#if onlyOne}
      <p class="px-2 py-1.5 text-sm text-muted-foreground" data-testid="people-columns-one">
        The table shows one column or more.
      </p>
    {/if}
    <DropdownMenu.Separator />
    <DropdownMenu.Item
      disabled={isDefault}
      reason={isDefault ? "The table shows the default columns." : undefined}
      onSelect={() => onChange([...DEFAULT_COLUMNS[lens]])}
    >
      Show the default columns
    </DropdownMenu.Item>
  </DropdownMenu.Content>
</DropdownMenu.Root>
