<script lang="ts">
  import CalendarDays from "@lucide/svelte/icons/calendar-days";
  import Filter from "@lucide/svelte/icons/funnel";
  import SlidersHorizontal from "@lucide/svelte/icons/sliders-horizontal";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Popover from "#lib/components/ui/popover/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { dataTypeLabel } from "#lib/utils/data-type-labels.svelte.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    disabled?: boolean;
    availableDataSources: string[];
    selectedDataSources: string[];
    presentDataTypes: string[];
    hiddenDataTypes: Set<string>;
    toggleDataType: (type: string) => void;
    showAllDataTypes: () => void;
  }

  let {
    disabled = false,
    availableDataSources,
    selectedDataSources = $bindable([]),
    presentDataTypes,
    hiddenDataTypes,
    toggleDataType,
    showAllDataTypes,
  }: Props = $props();
</script>

<div class="@container">
<div
  class="mb-6 flex flex-col gap-4 @sm:flex-row @sm:items-center @sm:justify-between"
>
  <div class="flex items-center gap-3">
    <div
      class="flex h-10 w-10 items-center justify-center rounded-xl bg-primary/10"
    >
      <CalendarDays class="h-5 w-5 text-primary" />
    </div>
    <div>
      <p class="text-sm text-muted-foreground">
        Multi-year heatmap of all your data
      </p>
    </div>
  </div>

  <!-- Filters -->
  <div class="flex items-center gap-2">
    <!-- Data Source Filter (multi-select) -->
    <div class="flex items-center gap-2">
      <Filter class="h-4 w-4 text-muted-foreground" />
      <Select.Root
        type="multiple"
        value={selectedDataSources}
        onValueChange={(v) => {
          selectedDataSources = v ?? [];
        }}
        disabled={disabled || availableDataSources.length === 0}
      >
        <Select.Trigger class="w-[200px]">
          <span class="truncate">
            {selectedDataSources.length === 0
              ? "All data sources"
              : selectedDataSources.length === 1
                ? dataTypeLabel(selectedDataSources[0])
                  : plural(selectedDataSources.length, [
                      "# source",
                      "# sources",
                    ])}
          </span>
        </Select.Trigger>
        <Select.Content>
          {#each availableDataSources as source (source)}
            <Select.Item value={source}>
              {dataTypeLabel(source)}
            </Select.Item>
          {/each}
        </Select.Content>
      </Select.Root>
    </div>

    <!-- Data Type Filter -->
    {#if presentDataTypes.length > 0}
      <Popover.Root>
        <Popover.Trigger>
          {#snippet child({ props }: { props: Record<string, unknown> })}
            <Button variant="outline" size="sm" {...props}>
              <SlidersHorizontal class="h-3.5 w-3.5" />
              Types
              {#if hiddenDataTypes.size > 0}
                <span
                  class="ml-1 rounded-full bg-primary px-1.5 py-0.5 text-2xs font-medium leading-none text-primary-foreground"
                >
                  {presentDataTypes.length -
                    hiddenDataTypes.size}/{presentDataTypes.length}
                </span>
              {/if}
            </Button>
          {/snippet}
        </Popover.Trigger>
        <Popover.Content class="w-56 p-3" align="end">
          <div class="mb-2 flex items-center justify-between">
            <span class="text-xs font-medium text-muted-foreground">
              Show data types
            </span>
            {#if hiddenDataTypes.size > 0}
              <Button variant="link" size="inline" onclick={showAllDataTypes}>
                Show all
              </Button>
            {/if}
          </div>
          <div class="space-y-1.5">
            {#each presentDataTypes as dataType (dataType)}
              <label
                class="flex cursor-pointer items-center gap-2 rounded px-1 py-0.5 text-sm hover:bg-muted/50"
              >
                <Checkbox
                  checked={!hiddenDataTypes.has(dataType)}
                  onCheckedChange={() => toggleDataType(dataType)}
                />
                {dataTypeLabel(dataType)}
              </label>
            {/each}
          </div>
        </Popover.Content>
      </Popover.Root>
    {/if}
  </div>
</div>
</div>
