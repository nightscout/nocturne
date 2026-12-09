<!--
  The sorts the column headings of the table reach, at every width and layout, including where the headings do not
  show. A sort the headings do not reach, as a saved view can hold, is listed too, so the menu always names the sort.
-->
<script lang="ts">
  import type { PeopleColumn, PeopleSort, TenantReviewThresholds } from "@nocturne/api-client";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { headingSorts } from "./people-columns.js";
  import { decodeSort, encodeSort } from "./people-query.js";
  import { sortChoiceLabel } from "./people-sort-text.svelte.js";

  interface Props {
    /** The sort the list is in; null for the API's own order. */
    sort: PeopleSort | null;
    onSort: (sort: PeopleSort | null) => void;
    /** The columns the table shows after the person. */
    columns: readonly PeopleColumn[];
    /** Whether the API's own order, with no sort, lists the flagged first; a data or flagged filter orders by name. */
    flaggedFirst: boolean;
    /** The review's band edges, which name the band sorts. */
    thresholds?: TenantReviewThresholds;
  }

  const { sort, onSort, columns, flaggedFirst, thresholds }: Props = $props();

  const id = $props.id();

  const choices = $derived.by(() => {
    const listed = headingSorts(columns);
    const kept = sort && !listed.some((choice) => encodeSort(choice) === encodeSort(sort)) ? [sort] : [];
    return [null, ...kept, ...listed];
  });

  const label = (choice: PeopleSort | null) => sortChoiceLabel(choice, flaggedFirst, thresholds);
</script>

<div class="flex grow items-center gap-2 @2xl:grow-0">
  <Label for="{id}-sort" class="shrink-0">Sort</Label>
  <Select.Root type="single" value={encodeSort(sort)} onValueChange={(value) => onSort(decodeSort(value) ?? null)}>
    <Select.Trigger id="{id}-sort" size="sm" class="w-full @2xl:w-64" data-testid="people-sort">
      {label(sort)}
    </Select.Trigger>
    <Select.Content>
      {#each choices as choice (encodeSort(choice))}
        <Select.Item value={encodeSort(choice)} label={label(choice)} />
      {/each}
    </Select.Content>
  </Select.Root>
</div>
