<script lang="ts" module>
  import { NightscoutEventType } from "#lib/constants/nightscout-event-types.js";
  import type { EntryRecord, LogRecord, LogCategoryId } from "#lib/constants/entry-categories.js";
  import { entryCategoryName } from "#lib/constants/entry-category-labels.svelte.js";
  import {
    getEntryStyle,
    isEntryRecord,
    recordMills,
    recordSource,
  } from "#lib/constants/entry-categories.js";
  import { spanDetails, spanName } from "#lib/utils/entry-summary.svelte.js";
  import type {
    Column,
    ColumnDef,
    Row,
    SortingState,
    ColumnFiltersState,
    VisibilityState,
    PaginationState,
  } from "@tanstack/table-core";
  import {
    getCoreRowModel,
    getSortedRowModel,
    getFilteredRowModel,
    getPaginationRowModel,
  } from "@tanstack/table-core";
  import {
    createSvelteTable,
    FlexRender,
    renderSnippet,
  } from "#lib/components/ui/data-table/index.js";
</script>

<script lang="ts">
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { PrintMode } from "#lib/components/charts/print/print-mode.svelte.js";
  import { notAvailableText } from "#lib/utils/access-text.svelte.js";
  import { cn } from "#lib/utils/index.js";
  import { distinct } from "#lib/utils/collections.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import ArrowUpDown from "@lucide/svelte/icons/arrow-up-down";
  import ArrowUp from "@lucide/svelte/icons/arrow-up";
  import ArrowDown from "@lucide/svelte/icons/arrow-down";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import {
    formatDateTimeCompact,
    formatInsulinDisplay,
    formatList,
    bgLabel,
    bgText,
  } from "#lib/utils/formatting.js";
  import { measuredMgdl } from "#lib/utils/shown-glucose.svelte.js";
  import { LOG_CATEGORIES } from "#lib/constants/entry-categories.js";
  import DataTableToolbar from "./DataTableToolbar.svelte";
  import DataTablePagination from "./DataTablePagination.svelte";
  import ColumnFilterPopover from "./ColumnFilterPopover.svelte";
  import { getDeviceEventTypeLabel } from "#lib/constants/device-event-types.svelte.js";

  interface Props {
    rows: LogRecord[];
    /** The viewer's access leaves out the records asked for. */
    withheld?: boolean;
    onDelete?: (row: LogRecord) => void;
    onBulkDelete?: (rows: LogRecord[]) => void;
    /** Opens an entry; an override or a temporary target has no editor. */
    onRowClick?: (row: EntryRecord) => void;
  }

  let { rows, withheld = false, onDelete, onBulkDelete, onRowClick }: Props = $props();

  const zone = getRecordZone();

  // Table state
  let sorting = $state<SortingState>([{ id: "time", desc: true }]);
  let columnFilters = $state<ColumnFiltersState>([]);
  let columnVisibility = $state<VisibilityState>({});
  let rowSelection = $state<Record<string, boolean>>({});
  let pagination = $state<PaginationState>({ pageIndex: 0, pageSize: 50 });
  let globalFilter = $state("");

  /** Columns that only carry controls, dropped from the printout. */
  const CONTROL_COLUMNS = new Set(["select", "actions"]);

  // Paper cannot page, so a printout carries every row the filters let through.
  const print = new PrintMode();

  interface FilterOption {
    value: string;
    label: string;
  }

  interface TypeFilterHeaderProps {
    typeFilterOptions: FilterOption[];
    selectedTypes: string[];
    toggleTypeFilter: (kind: string) => void;
    clearTypeFilter: () => void;
  }

  interface SourceFilterHeaderProps {
    uniqueSources: string[];
    selectedSources: string[];
    toggleSourceFilter: (source: string) => void;
    clearSourceFilter: () => void;
  }

  // Column filter states
  let selectedTypes = $state<string[]>([]);
  let selectedSources = $state<string[]>([]);

  // Map category IDs to display labels
  const categoryLabels: Record<LogCategoryId, string> = {
    bolus: "Bolus",
    carbs: "Carb intake",
    bgCheck: "BG check",
    note: "Note",
    deviceEvent: "Device event",
    basalInjection: "Long-acting injection",
    override: "Override",
    temporaryTarget: "Temporary target",
  };

  // Compute unique sources from data
  let uniqueSources = $derived(distinct(rows.map((r) => recordSource(r) || null)).sort());

  // Format functions
  function formatNumber(value: number | undefined | null, unit?: string): string {
    if (value === undefined || value === null) return "\u2014";
    const formatted = Number.isInteger(value) ? value.toString() : value.toFixed(1);
    return unit ? `${formatted}${unit}` : formatted;
  }

  function formatUnits(units: number | undefined): string {
    return units == null ? "\u2014" : `${formatInsulinDisplay(units)}U`;
  }

  function formatMills(mills: number | undefined): string {
    if (!mills) return "\u2014";
    return formatDateTimeCompact(mills, zone.current);
  }

  /** Get the primary value column content for an entry record */
  function getPrimaryValue(record: LogRecord): string {
    switch (record.kind) {
      case "bolus":
        return formatUnits(record.data.insulin);
      case "carbs":
        return formatNumber(record.data.carbs, "g");
      case "bgCheck": {
        const mgdl = measuredMgdl(record.data.mgdl);
        return mgdl !== null ? `${bgText(mgdl)} ${bgLabel()}` : "\u2014";
      }
      case "note":
        return record.data.text
          ? record.data.text.length > 40
            ? record.data.text.slice(0, 40) + "\u2026"
            : record.data.text
          : "\u2014";
      case "deviceEvent":
        return record.data.eventType ? getDeviceEventTypeLabel(record.data.eventType) : "\u2014";
      case "basalInjection":
        return formatUnits(record.data.units);
      case "override":
      case "temporaryTarget":
        return spanName(record.data);
    }
  }

  /** Get details column content */
  function getDetails(record: LogRecord): string {
    switch (record.kind) {
      case "bolus": {
        const parts: string[] = [];
        if (record.data.bolusType) parts.push(record.data.bolusType);
        if (record.data.automatic) parts.push("Auto");
        return parts.length > 0 ? parts.join(" \u00B7 ") : "\u2014";
      }
      case "carbs":
        return "\u2014";
      case "bgCheck":
        return record.data.glucoseType ?? "\u2014";
      case "note": {
        const parts: string[] = [];
        if (record.data.eventType) parts.push(record.data.eventType);
        if (
          record.data.isAnnouncement &&
          record.data.eventType !== NightscoutEventType.Announcement
        )
          parts.push("Announcement");
        return parts.length > 0 ? parts.join(" \u00B7 ") : "\u2014";
      }
      case "deviceEvent":
        return record.data.notes
          ? record.data.notes.length > 30
            ? record.data.notes.slice(0, 30) + "\u2026"
            : record.data.notes
          : "\u2014";
      case "basalInjection":
        return record.data.insulinContext?.insulinName ?? "\u2014";
      case "override":
      case "temporaryTarget":
        return spanDetails(record.data);
    }
  }

  // Column definitions
  const columns: ColumnDef<LogRecord, unknown>[] = [
    // Selection column
    {
      id: "select",
      header: ({ table }) => {
        const checked = table.getIsAllPageRowsSelected();
        const indeterminate = table.getIsSomePageRowsSelected();
        return renderSnippet(selectHeaderSnippet, {
          checked,
          indeterminate,
          table,
        });
      },
      cell: ({ row }) => {
        const checked = row.getIsSelected();
        return renderSnippet(selectCellSnippet, { checked, row });
      },
      enableSorting: false,
      enableHiding: false,
      size: 40,
    },
    // Time column
    {
      id: "time",
      accessorFn: recordMills,
      header: ({ column }) => renderSnippet(sortableHeaderSnippet, { column, label: "Time" }),
      cell: ({ row }) => formatMills(recordMills(row.original)),
      sortingFn: (rowA, rowB) =>
        (recordMills(rowA.original) ?? 0) - (recordMills(rowB.original) ?? 0),
    },
    // Type column
    {
      id: "type",
      accessorFn: (row) => row.kind,
      header: () =>
        renderSnippet(typeFilterHeaderSnippet, {
          typeFilterOptions,
          selectedTypes,
          toggleTypeFilter,
          clearTypeFilter,
        }),
      cell: ({ row }) => {
        const label = categoryLabels[row.original.kind];
        const styles = getEntryStyle(row.original.kind);
        return renderSnippet(typeBadgeSnippet, { label, styles });
      },
      filterFn: (row, _id, filterValue: string[]) => {
        if (!filterValue.length) return true;
        return filterValue.includes(row.original.kind);
      },
    },
    // Value column (insulin/carbs/glucose/text/event type depending on kind)
    {
      id: "value",
      header: ({ column }) =>
        renderSnippet(sortableHeaderSnippet, {
          column,
          label: "Value",
        }),
      cell: ({ row }) => getPrimaryValue(row.original),
      accessorFn: (row) => {
        switch (row.kind) {
          case "bolus":
            return row.data.insulin ?? 0;
          case "carbs":
            return row.data.carbs ?? 0;
          case "bgCheck":
            return row.data.mgdl ?? 0;
          default:
            return 0;
        }
      },
      sortingFn: (rowA, rowB) => {
        const valA = (() => {
          switch (rowA.original.kind) {
            case "bolus":
              return rowA.original.data.insulin ?? 0;
            case "carbs":
              return rowA.original.data.carbs ?? 0;
            case "bgCheck":
              return rowA.original.data.mgdl ?? 0;
            default:
              return 0;
          }
        })();
        const valB = (() => {
          switch (rowB.original.kind) {
            case "bolus":
              return rowB.original.data.insulin ?? 0;
            case "carbs":
              return rowB.original.data.carbs ?? 0;
            case "bgCheck":
              return rowB.original.data.mgdl ?? 0;
            default:
              return 0;
          }
        })();
        return valA - valB;
      },
    },
    // Details column
    {
      id: "details",
      header: "Details",
      cell: ({ row }) => getDetails(row.original),
      enableSorting: false,
    },
    // Source column
    {
      id: "source",
      accessorFn: recordSource,
      header: () =>
        renderSnippet(sourceFilterHeaderSnippet, {
          uniqueSources,
          selectedSources,
          toggleSourceFilter,
          clearSourceFilter,
        }),
      cell: ({ row }) => {
        const source = recordSource(row.original);
        if (!source) return "\u2014";
        return source.length > 25 ? source.slice(0, 25) + "\u2026" : source;
      },
      filterFn: (row, _id, filterValue: string[]) => {
        if (!filterValue.length) return true;
        const source = recordSource(row.original) || "";
        return filterValue.includes(source);
      },
    },
    // Actions column
    {
      id: "actions",
      header: "",
      cell: ({ row }) => renderSnippet(actionsSnippet, { entry: row.original }),
      enableSorting: false,
      enableHiding: false,
      size: 50,
    },
  ];

  // The table memoizes on this array's identity, so it is made once per change of the handlers.
  const offeredColumns = $derived(
    columns.filter(
      (column) => (onBulkDelete || column.id !== "select") && (onDelete || column.id !== "actions")
    )
  );

  // Create the table
  const table = createSvelteTable({
    get data() {
      return rows;
    },
    get columns() {
      return offeredColumns;
    },
    getRowId: (row) => row.data.id ?? "",
    getCoreRowModel: getCoreRowModel(),
    getSortedRowModel: getSortedRowModel(),
    getFilteredRowModel: getFilteredRowModel(),
    getPaginationRowModel: getPaginationRowModel(),
    onSortingChange: (updater) => {
      sorting = typeof updater === "function" ? updater(sorting) : updater;
    },
    onColumnFiltersChange: (updater) => {
      columnFilters = typeof updater === "function" ? updater(columnFilters) : updater;
    },
    onColumnVisibilityChange: (updater) => {
      columnVisibility = typeof updater === "function" ? updater(columnVisibility) : updater;
    },
    onRowSelectionChange: (updater) => {
      rowSelection = typeof updater === "function" ? updater(rowSelection) : updater;
    },
    onPaginationChange: (updater) => {
      pagination = typeof updater === "function" ? updater(pagination) : updater;
    },
    onGlobalFilterChange: (updater) => {
      globalFilter = typeof updater === "function" ? updater(globalFilter) : updater;
    },
    globalFilterFn: (row, _columnId, filterValue) => {
      const search = filterValue.toLowerCase();
      const r = row.original;
      const values: string[] = [categoryLabels[r.kind]];

      switch (r.kind) {
        case "bolus":
          if (r.data.bolusType) values.push(r.data.bolusType);
          break;
        case "carbs":
          break;
        case "bgCheck":
          if (r.data.glucoseType) values.push(r.data.glucoseType);
          break;
        case "note":
          if (r.data.text) values.push(r.data.text);
          if (r.data.eventType) values.push(r.data.eventType);
          break;
        case "deviceEvent":
          if (r.data.eventType) values.push(r.data.eventType);
          if (r.data.notes) values.push(r.data.notes);
          break;
        case "basalInjection":
          if (r.data.insulinContext?.insulinName) values.push(r.data.insulinContext.insulinName);
          if (r.data.notes) values.push(r.data.notes);
          break;
        case "override":
        case "temporaryTarget":
          values.push(spanName(r.data));
          if (r.data.source) values.push(r.data.source);
          break;
      }

      if (isEntryRecord(r)) {
        if (r.data.dataSource) values.push(r.data.dataSource);
        if (r.data.app) values.push(r.data.app);
        if (r.data.device) values.push(r.data.device);
      }

      return values.join(" ").toLowerCase().includes(search);
    },
    state: {
      get sorting() {
        return sorting;
      },
      get columnFilters() {
        return columnFilters;
      },
      get columnVisibility() {
        return columnVisibility;
      },
      get rowSelection() {
        return rowSelection;
      },
      get pagination() {
        return pagination;
      },
      get globalFilter() {
        return globalFilter;
      },
    },
    enableRowSelection: true,
  });

  // A row the filters hide stays selected, and only counts again once it is shown.
  const selectedRows = $derived(
    table.getFilteredSelectedRowModel().rows.map((row) => row.original)
  );

  const visibleRows = $derived(
    print.active ? table.getPrePaginationRowModel().rows : table.getRowModel().rows
  );

  function handleBulkDelete() {
    if (onBulkDelete && selectedRows.length > 0) {
      onBulkDelete(selectedRows);
    }
  }

  function clearSelection() {
    rowSelection = {};
  }

  // Filter helper functions
  function toggleTypeFilter(kind: string) {
    if (selectedTypes.includes(kind)) {
      selectedTypes = selectedTypes.filter((t) => t !== kind);
    } else {
      selectedTypes = [...selectedTypes, kind];
    }
    applyTypeFilter();
  }

  function clearTypeFilter() {
    selectedTypes = [];
    applyTypeFilter();
  }

  function applyTypeFilter() {
    const column = table.getColumn("type");
    if (column) {
      column.setFilterValue(selectedTypes.length > 0 ? selectedTypes : undefined);
    }
  }

  function toggleSourceFilter(source: string) {
    if (selectedSources.includes(source)) {
      selectedSources = selectedSources.filter((s) => s !== source);
    } else {
      selectedSources = [...selectedSources, source];
    }
    applySourceFilter();
  }

  function clearSourceFilter() {
    selectedSources = [];
    applySourceFilter();
  }

  function applySourceFilter() {
    const column = table.getColumn("source");
    if (column) {
      column.setFilterValue(selectedSources.length > 0 ? selectedSources : undefined);
    }
  }

  const printFilters = $derived([
    ...(globalFilter.trim() ? [`Filtered by search "${globalFilter.trim()}".`] : []),
    ...(selectedTypes.length > 0
      ? [
          `Filtered by type: ${formatList(selectedTypes.map((t) => typeFilterOptions.find((o) => o.value === t)?.label ?? t))}.`,
        ]
      : []),
    ...(selectedSources.length > 0 ? [`Filtered by source: ${formatList(selectedSources)}.`] : []),
  ]);

  const typeFilterOptions: FilterOption[] = Object.values(LOG_CATEGORIES).map((cat) => ({
    value: cat.id,
    label: entryCategoryName(cat.id),
  }));
</script>

<!-- Snippets for cell rendering -->
{#snippet selectHeaderSnippet({
  checked,
  indeterminate,
  table: t,
}: {
  checked: boolean;
  indeterminate: boolean;
  table: typeof table;
})}
  <Checkbox
    {checked}
    {indeterminate}
    onCheckedChange={(value: boolean) => t.toggleAllPageRowsSelected(!!value)}
    aria-label="Select all"
  />
{/snippet}

{#snippet selectCellSnippet({ checked, row }: { checked: boolean; row: Row<LogRecord> })}
  <Checkbox
    {checked}
    onCheckedChange={(value: boolean) => row.toggleSelected(!!value)}
    aria-label="Select row"
  />
{/snippet}

{#snippet sortableHeaderSnippet({
  column,
  label,
}: {
  column: Column<LogRecord, unknown>;
  label: string;
})}
  <span class="hidden print:inline">{label}</span>
  <Button
    variant="ghost"
    size="sm"
    class="-ml-3 print:hidden"
    onclick={() => column.toggleSorting()}
  >
    {label}
    {#if column.getIsSorted() === "asc"}
      <ArrowUp class="ml-2 h-4 w-4" />
    {:else if column.getIsSorted() === "desc"}
      <ArrowDown class="ml-2 h-4 w-4" />
    {:else}
      <ArrowUpDown class="ml-2 h-4 w-4" />
    {/if}
  </Button>
{/snippet}

{#snippet typeBadgeSnippet({
  label,
  styles,
}: {
  label: string;
  styles: ReturnType<typeof getEntryStyle>;
})}
  <Badge variant={styles.badge} class="print:hidden">
    {label}
  </Badge>
  <span class="hidden print:inline">{label}</span>
{/snippet}

{#snippet typeFilterHeaderSnippet({
  typeFilterOptions,
  selectedTypes,
  toggleTypeFilter,
  clearTypeFilter,
}: TypeFilterHeaderProps)}
  <ColumnFilterPopover
    label="Type"
    options={typeFilterOptions}
    selected={selectedTypes}
    onToggle={toggleTypeFilter}
    onClear={clearTypeFilter}
  />
{/snippet}

{#snippet sourceFilterHeaderSnippet({
  uniqueSources,
  selectedSources,
  toggleSourceFilter,
  clearSourceFilter,
}: SourceFilterHeaderProps)}
  <ColumnFilterPopover
    label="Source"
    options={uniqueSources.map((source: string) => ({
      value: source,
      label: source,
    }))}
    selected={selectedSources}
    searchable={true}
    searchPlaceholder="Search sources..."
    onToggle={toggleSourceFilter}
    onClear={clearSourceFilter}
  />
{/snippet}

{#snippet actionsSnippet({ entry }: { entry: LogRecord })}
  <div class="flex items-center gap-1">
    {#if onDelete}
      <Button
        variant="ghost-destructive"
        size="icon-sm"
        onclick={() => onDelete(entry)}
        title="Delete"
      >
        <Trash2 class="h-4 w-4" />
      </Button>
    {/if}
  </div>
{/snippet}

<!-- Table UI -->
<div class="space-y-4">
  <div class="print:hidden">
    <DataTableToolbar
      bind:globalFilter
      {table}
      selectedCount={selectedRows.length}
      onClearSelection={clearSelection}
      onBulkDelete={handleBulkDelete}
    />
  </div>
  {#if printFilters.length > 0}
    <div class="hidden flex-col text-xs text-muted-foreground print:flex">
      {#each printFilters as filter (filter)}
        <p>{filter}</p>
      {/each}
    </div>
  {/if}

  <!-- Table -->
  <div class="rounded-md border">
    <Table.Root>
      <Table.Header>
        {#each table.getHeaderGroups() as headerGroup (headerGroup.id)}
          <Table.Row>
            {#each headerGroup.headers as header (header.id)}
              <Table.Head
                class={cn(
                  "whitespace-nowrap w-(--col-w)",
                  CONTROL_COLUMNS.has(header.column.id) && "print:hidden"
                )}
                style={header.getSize() ? `--col-w: ${header.getSize()}px` : undefined}
              >
                {#if !header.isPlaceholder}
                  <FlexRender
                    content={header.column.columnDef.header}
                    context={header.getContext()}
                  />
                {/if}
              </Table.Head>
            {/each}
          </Table.Row>
        {/each}
      </Table.Header>
      <Table.Body>
        {#each visibleRows as row (row.id)}
          <Table.Row
            data-testid="treatment-row"
            data-state={row.getIsSelected() ? "selected" : undefined}
            class={onRowClick && isEntryRecord(row.original) ? "cursor-pointer" : ""}
            onclick={(e: MouseEvent) => {
              const target = e.target;
              if (
                target instanceof Element &&
                target.closest('button, input[type="checkbox"], [role="checkbox"]')
              )
                return;
              if (isEntryRecord(row.original)) onRowClick?.(row.original);
            }}
          >
            {#each row.getVisibleCells() as cell (cell.id)}
              <Table.Cell class={cn("py-2", CONTROL_COLUMNS.has(cell.column.id) && "print:hidden")}>
                <FlexRender content={cell.column.columnDef.cell} context={cell.getContext()} />
              </Table.Cell>
            {/each}
          </Table.Row>
        {:else}
          <Table.Row>
            <Table.Cell variant="muted" colspan={columns.length} class="h-24 text-center">
              {withheld ? notAvailableText() : "No records found."}
            </Table.Cell>
          </Table.Row>
        {/each}
      </Table.Body>
    </Table.Root>
  </div>

  <div class="print:hidden">
    <DataTablePagination
      {table}
      selectedCount={selectedRows.length}
      totalCount={table.getFilteredRowModel().rows.length}
    />
  </div>
</div>
