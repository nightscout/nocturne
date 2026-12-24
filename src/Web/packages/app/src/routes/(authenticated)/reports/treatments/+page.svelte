<script lang="ts">
  import { page } from "$app/state";
  import { replaceState } from "$app/navigation";
  import { Debounced } from "runed";

  import {
    TreatmentsDataTable,
    TreatmentEditDialog,
    TreatmentCategoryTabs,
    TreatmentStatsCard,
  } from "#lib/components/treatments/index.js";
  import {
    mergeEntryRecords,
    mergeLogRecords,
    countLogRecords,
    filterLogRecords,
    isEntryRecord,
    isLogCategoryFilter,
    recordMills,
    TREATMENT_LOG_CATEGORY,
    type EntryCategoryId,
    type EntryRecord,
    type LogCategoryFilter,
    type LogRecord,
    ENTRY_CATEGORIES,
  } from "#lib/constants/entry-categories.js";
  import {
    categoriesNamed,
    entryCategoryName,
  } from "#lib/constants/entry-category-labels.svelte.js";

  import { canWriteEntryKind } from "#lib/components/entries/can-log-events.js";
  import { NotAvailable } from "#lib/components/shared/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import Calendar from "@lucide/svelte/icons/calendar";
  import X from "@lucide/svelte/icons/x";
  import Plus from "@lucide/svelte/icons/plus";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Utensils from "@lucide/svelte/icons/utensils";
  import Droplet from "@lucide/svelte/icons/droplet";
  import FileText from "@lucide/svelte/icons/file-text";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import {
    bgLabel,
    formatCarbDisplay,
    formatDateTimeCompact,
    formatInsulinDisplay,
    formatNumber,
    formatNumericDate,
    bgText,
  } from "#lib/utils/formatting.js";
  import { toast } from "svelte-sonner";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";

  // Import remote function forms and commands
  import {
    getTreatmentsData,
    deleteEntryForm,
    bulkDeleteEntries,
    updateEntry,
    createEntry,
  } from "./data.remote";
  import { toCreateEntryInput, toUpdateEntryInput } from "./entry-request";
  import { plural } from "#lib/utils/plural.js";
  import { spanDetails, spanName } from "#lib/utils/entry-summary.svelte.js";
  import { getStats as getTreatmentLogStats } from "#lib/api/generated/treatmentLogs.generated.remote.js";

  // Get shared date params from context (set by reports layout)
  const reportsParams = requireDateParamsContext(7);

  const readTreatments = documentAnswers().over("getTreatmentsData", getTreatmentsData);
  const reportsResource = contextResource(() => readTreatments(reportsParams.dateRangeInput), {
    errorTitle: "Error loading treatments",
    dateParams: reportsParams,
  });

  const entryRows = $derived(
    mergeEntryRecords({
      boluses: reportsResource.current?.boluses,
      carbIntakes: reportsResource.current?.carbIntakes,
      bgChecks: reportsResource.current?.bgChecks,
      notes: reportsResource.current?.notes,
      deviceEvents: reportsResource.current?.deviceEvents,
      basalInjections: reportsResource.current?.basalInjections,
    })
  );
  const allRows = $derived(
    mergeLogRecords(entryRows, {
      overrides: reportsResource.current?.overrides,
      temporaryTargets: reportsResource.current?.temporaryTargets,
    })
  );
  const withheld = $derived(reportsResource.current?.withheld ?? []);
  const dateInfo = $derived(reportsResource.date);

  const writableKinds = $derived(
    Object.values(ENTRY_CATEGORIES).filter((category) => canWriteEntryKind(category.id))
  );
  const canWrite = $derived(writableKinds.length > 0);

  const counts = $derived(countLogRecords(allRows));

  // State
  const initialCategory = page.url.searchParams.get("category");
  const initialSearch = page.url.searchParams.get("search");

  let activeCategory = $state<LogCategoryFilter>(
    isLogCategoryFilter(initialCategory) ? initialCategory : "all"
  );
  let searchQuery = $state(initialSearch || "");
  const debouncedSearch = new Debounced(() => searchQuery.trim(), 300);

  // The stats endpoint takes the range getTreatmentsData resolved on the
  // patient's calendar, so it waits for that range.
  const pendingStats = { loading: true, error: null, current: undefined, refresh: () => {} };
  const statsResource = contextResource(
    () => {
      const range = reportsResource.current?.dateRange;
      if (!range) return pendingStats;
      return getTreatmentLogStats({
        from: range.from,
        to: range.to,
        dayCount: range.dayCount,
        category: TREATMENT_LOG_CATEGORY[activeCategory],
        search: debouncedSearch.current || undefined,
        kindsNamed: categoriesNamed(debouncedSearch.current).map(
          (id) => TREATMENT_LOG_CATEGORY[id]
        ),
      });
    },
    { errorTitle: "Error loading treatments" }
  );

  function refreshData() {
    reportsResource.refresh();
    statsResource.refresh();
  }

  // Modal states
  let showDeleteConfirm = $state(false);
  let showBulkDeleteConfirm = $state(false);
  let rowToDelete = $state<LogRecord | null>(null);
  const deleteForm = $derived(deleteEntryForm.for(rowToDelete?.data.id || ""));
  let rowsToDelete = $state<LogRecord[]>([]);

  // Edit dialog states
  let editDialogOpen = $state(false);
  let editRecord = $state<EntryRecord | null>(null);
  let editLoading = $state(false);

  // Reflect the open edit dialog in the URL (?edit=<kind>:<id>) so it can be
  // reloaded and deep-linked. The token is resolved against the loaded rows.
  const EDIT_PARAM = "edit";
  const editHistoryParam = {
    name: EDIT_PARAM,
    value: () => (editRecord?.data.id ? `${editRecord.kind}:${editRecord.data.id}` : ""),
  };

  // On load (or deep link), open the dialog for the record named in ?edit=.
  // Runs once data is available; clears the param if the record isn't in range.
  let restoredFromUrl = false;
  $effect(() => {
    if (restoredFromUrl || !reportsResource.current) return;
    const token = page.url.searchParams.get(EDIT_PARAM);
    if (!token) {
      restoredFromUrl = true;
      return;
    }
    const sep = token.indexOf(":");
    const kind = sep === -1 ? token : token.slice(0, sep);
    const id = sep === -1 ? "" : token.slice(sep + 1);
    const found = entryRows.find((r) => r.kind === kind && r.data.id === id);
    restoredFromUrl = true;
    if (found) {
      editRecord = found;
      editDialogOpen = true;
    } else {
      // Stale / out-of-range link: drop the param so the URL isn't misleading.
      const url = new URL(page.url.href);
      url.searchParams.delete(EDIT_PARAM);
      // eslint-disable-next-line svelte/no-navigation-without-resolve -- the current page's URL minus one param, already resolved
      replaceState(url, page.state);
    }
  });

  const editCorrelatedRecords = $derived.by(() => {
    if (!editRecord?.data.correlationId) return [];
    return entryRows.filter(
      (r) =>
        r.data.correlationId === editRecord!.data.correlationId && r.data.id !== editRecord!.data.id
    );
  });

  // Loading states
  let isLoading = $state(false);

  const filteredRows = $derived(
    filterLogRecords(allRows, {
      category: activeCategory,
      search: searchQuery,
      named: categoriesNamed(searchQuery),
    })
  );

  // Handlers
  // Filters are reflected in the URL via SvelteKit shallow routing, so a filtered
  // log can be refreshed and shared and `page.url` stays authoritative (the edit
  // dialog reads it to keep its `?edit=` param in sync).
  function setFilterParam(name: string, value: string) {
    const url = new URL(page.url.href);
    if (value) url.searchParams.set(name, value);
    else url.searchParams.delete(name);
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- the current page's URL with one param changed, already resolved
    replaceState(url, page.state);
  }

  function setCategory(category: LogCategoryFilter) {
    activeCategory = category;
    setFilterParam("category", category === "all" ? "" : category);
  }

  function setSearch(value: string) {
    searchQuery = value;
    setFilterParam("search", value.trim());
  }

  function clearFilters() {
    setSearch("");
    setCategory("all");
  }

  const deletedText = (count: number) => plural(count, ["Deleted # entry.", "Deleted # entries."]);

  const failedText = (count: number) =>
    plural(count, ["# entry was not deleted.", "# entries were not deleted."]);

  function confirmDelete(row: LogRecord) {
    rowToDelete = row;
    showDeleteConfirm = true;
  }

  function confirmBulkDelete(rows: LogRecord[]) {
    rowsToDelete = rows;
    showBulkDeleteConfirm = true;
  }

  function handleRowClick(record: EntryRecord) {
    editRecord = record;
    editDialogOpen = true;
  }

  // Build an empty record of the chosen kind to open the dialog in "create"
  // mode. The dialog keys off the absent id to switch its title/buttons and the
  // save handler routes id-less records to createEntry.
  function makeBlankRecord(kind: EntryCategoryId): EntryRecord {
    const data = {
      mills: Date.now(),
      utcOffset: -new Date().getTimezoneOffset(),
    };
    switch (kind) {
      case "bolus":
        return { kind, data };
      case "carbs":
        return { kind, data };
      case "bgCheck":
        return { kind, data };
      case "note":
        return { kind, data };
      case "deviceEvent":
        return { kind, data };
      case "basalInjection":
        return { kind, data };
    }
  }

  function handleAddTreatment(kind: EntryCategoryId) {
    editRecord = makeBlankRecord(kind);
    editDialogOpen = true;
  }

  const addKindIcons: Record<EntryCategoryId, typeof Plus> = {
    bolus: Syringe,
    carbs: Utensils,
    bgCheck: Droplet,
    note: FileText,
    deviceEvent: Smartphone,
    basalInjection: Syringe,
  };

  function handleEditClose() {
    editDialogOpen = false;
    editRecord = null;
  }

  async function handleEditSave(record: EntryRecord) {
    editLoading = true;
    try {
      if (record.data.id) {
        await updateEntry(toUpdateEntryInput(record));
        toast.success("Record updated successfully");
      } else {
        await createEntry(toCreateEntryInput(record));
        toast.success("Record created successfully");
      }
      editDialogOpen = false;
      editRecord = null;
      refreshData();
    } catch (error) {
      console.error("Save error:", error);
      toast.error(record.data.id ? "Failed to update record" : "Failed to create record");
    } finally {
      editLoading = false;
    }
  }

  async function handleEditDelete(record: EntryRecord) {
    editDialogOpen = false;
    editRecord = null;
    confirmDelete(record);
  }

  let hasActiveFilters = $derived(searchQuery.trim() !== "" || activeCategory !== "all");

  function formatRowTime(record: LogRecord): string {
    const mills = recordMills(record);
    if (!mills) return "Unknown";
    return formatDateTimeCompact(new Date(mills).toISOString());
  }

  function getDeleteDescription(record: LogRecord): string {
    switch (record.kind) {
      case "bolus":
        return record.data.insulin ? `${formatInsulinDisplay(record.data.insulin)}U` : "Bolus";
      case "carbs":
        return record.data.carbs ? `${formatCarbDisplay(record.data.carbs)}g` : "Carb intake";
      case "bgCheck":
        return record.data.mgdl ? `${bgText(record.data.mgdl)} ${bgLabel()}` : "BG check";
      case "note":
        return record.data.text
          ? record.data.text.length > 50
            ? record.data.text.slice(0, 50) + "..."
            : record.data.text
          : "Note";
      case "deviceEvent":
        return record.data.eventType ?? "Device event";
      case "basalInjection":
        return record.data.units ? `${record.data.units}U basal` : "Long-acting injection";
      case "override":
      case "temporaryTarget":
        return `${spanName(record.data)} · ${spanDetails(record.data)}`;
    }
  }
</script>

{#snippet keepsRunningNote(records: LogRecord[])}
  {#if records.some((record) => !isEntryRecord(record))}
    <p class="mt-3 text-sm text-muted-foreground">
      This does not stop an override or a temporary target in the app that started it. To stop it,
      use that app. If this record replaced an earlier one, that one can become active again until
      its own end.
    </p>
  {/if}
{/snippet}

{#if reportsResource.current}
  <div class="@container space-y-6">
    <!-- Header -->
    <div class="space-y-2 print:hidden">
      <div class="flex items-center justify-center gap-2 text-sm text-muted-foreground">
        <Calendar class="h-4 w-4" />
        <span>{formatNumericDate(dateInfo.from)} – {formatNumericDate(dateInfo.to)}</span>
        <span class="text-muted-foreground/50">•</span>
        <span>{formatNumber(allRows.length)} records</span>
      </div>
      <p class="mx-auto max-w-2xl text-center text-muted-foreground">
        Review and manage your insulin doses, carb entries, BG checks, notes, device events,
        overrides, and temporary targets. Use filters to find specific records.
      </p>
    </div>
    {#if hasActiveFilters}
      <p class="hidden text-sm print:block">
        Showing {formatNumber(filteredRows.length)} of {formatNumber(allRows.length)} records
        {#if activeCategory !== "all"}· {entryCategoryName(activeCategory)}{/if}
        {#if searchQuery.trim()}· matching "{searchQuery.trim()}"{/if}
      </p>
    {/if}

    {#if statsResource.current}
      <TreatmentStatsCard
        treatmentSummary={statsResource.current.treatmentSummary}
        counts={statsResource.current.counts ?? {}}
      />
    {/if}

    {#if withheld.length > 0}
      <NotAvailable parts={withheld.map(entryCategoryName)} class="py-0" />
    {/if}

    <!-- Category Tabs — view toggle, print chaff -->
    <div class="print:hidden">
      <TreatmentCategoryTabs
        {activeCategory}
        categoryCounts={counts}
        {withheld}
        onChange={setCategory}
      />
    </div>

    <!-- Filters Panel — search + add controls, print chaff -->
    <Card.Root class="print:hidden">
      <Card.Content class="@container p-4">
        <div class="flex flex-col gap-4 @lg:flex-row @lg:items-end @lg:justify-between">
          <div class="flex flex-1 flex-col gap-4 @lg:flex-row @lg:items-end">
            <div class="flex-1 max-w-sm">
              <Label for="search">Search</Label>
              <Input
                id="search"
                type="text"
                placeholder="Search records..."
                value={searchQuery}
                oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
                  setSearch(e.currentTarget.value)
                }
              />
            </div>
          </div>

          <div class="flex items-center gap-2">
            {#if hasActiveFilters}
              <Button variant="ghost" size="sm" onclick={clearFilters}>
                <X class="mr-1 h-4 w-4" />
                Clear filters
              </Button>
            {/if}
            {#if canWrite}
              <DropdownMenu.Root>
                <DropdownMenu.Trigger>
                  {#snippet child({ props }: { props: Record<string, unknown> })}
                    <Button {...props} size="sm">
                      <Plus class="mr-1 h-4 w-4" />
                      Add treatment
                    </Button>
                  {/snippet}
                </DropdownMenu.Trigger>
                <DropdownMenu.Content align="end">
                  {#each writableKinds as cat (cat.id)}
                    {@const Icon = addKindIcons[cat.id]}
                    <DropdownMenu.Item onclick={() => handleAddTreatment(cat.id)}>
                      <Icon class="mr-2 h-4 w-4 {cat.colorClass}" />
                      {entryCategoryName(cat.id)}
                    </DropdownMenu.Item>
                  {/each}
                </DropdownMenu.Content>
              </DropdownMenu.Root>
            {/if}
          </div>
        </div>

        {#if hasActiveFilters}
          <div class="mt-4 flex flex-wrap items-center gap-2 pt-4 border-t text-sm">
            <span class="text-muted-foreground">Showing:</span>
            <span class="font-medium">{filteredRows.length} of {allRows.length}</span>

            {#if activeCategory !== "all"}
              <Badge
                variant="secondary"
                onremove={() => setCategory("all")}
                removeLabel="Clear category filter"
              >
                {entryCategoryName(activeCategory)}
              </Badge>
            {/if}

            {#if searchQuery.trim()}
              <Badge variant="outline" onremove={() => setSearch("")} removeLabel="Clear search">
                "{searchQuery}"
              </Badge>
            {/if}
          </div>
        {/if}
      </Card.Content>
    </Card.Root>

    <!-- Data Table -->
    <Card.Root>
      <Card.Content class="p-0">
        <div class="w-full overflow-x-auto print:overflow-visible">
          <TreatmentsDataTable
            rows={filteredRows}
            withheld={activeCategory !== "all" && withheld.includes(activeCategory)}
            onDelete={canWrite ? confirmDelete : undefined}
            onBulkDelete={canWrite ? confirmBulkDelete : undefined}
            onRowClick={canWrite ? handleRowClick : undefined}
          />
        </div>
      </Card.Content>
    </Card.Root>

    <!-- Footer -->
    <div class="text-center text-xs text-muted-foreground print:hidden">
      <p>
        Report generated from {formatNumber(allRows.length)} records between
        {formatNumericDate(dateInfo.from)} and {formatNumericDate(dateInfo.to)}
      </p>
    </div>
  </div>

  <!-- Delete Confirmation Modal -->
  {#if showDeleteConfirm && rowToDelete}
    <div
      class="fixed inset-0 z-50 flex items-center justify-center bg-black/50 p-4"
      role="dialog"
      aria-modal="true"
    >
      <Card.Root class="w-full max-w-md">
        <Card.Header>
          <Card.Title>Delete record</Card.Title>
          <Card.Description>
            Are you sure you want to delete this record? This action cannot be undone.
          </Card.Description>
        </Card.Header>

        <Card.Content>
          <Alert.Root>
            <Alert.Title>Details</Alert.Title>
            <Alert.Description>
              <div class="space-y-1 text-sm">
                <div>
                  <strong>Time:</strong>
                  {formatRowTime(rowToDelete)}
                </div>
                <div>
                  <strong>Type:</strong>
                  {entryCategoryName(rowToDelete.kind)}
                </div>
                <div>
                  <strong>Value:</strong>
                  {getDeleteDescription(rowToDelete)}
                </div>
              </div>
            </Alert.Description>
          </Alert.Root>
          {@render keepsRunningNote([rowToDelete])}
        </Card.Content>

        <Card.Footer class="flex gap-3">
          <Button
            type="button"
            variant="secondary"
            class="flex-1"
            onclick={() => {
              showDeleteConfirm = false;
              rowToDelete = null;
            }}
            disabled={isLoading}
          >
            Cancel
          </Button>
          <form
            {...deleteForm.enhance(async ({ submit }) => {
              isLoading = true;
              try {
                if (!(await submit())) {
                  toast.error(deleteForm.fields.allIssues()?.[0]?.message ?? "Failed to delete");
                  return;
                }
                toast.success("Deleted successfully");
                showDeleteConfirm = false;
                rowToDelete = null;
                refreshData();
              } catch (error) {
                console.error("Delete error:", error);
                toast.error("Failed to delete");
              } finally {
                isLoading = false;
              }
            })}
            class="flex-1"
          >
            <input {...deleteForm.fields.entryId.as("hidden", rowToDelete.data.id ?? "")} />
            <input {...deleteForm.fields.entryKind.as("hidden", rowToDelete.kind)} />
            <Button type="submit" variant="destructive" class="w-full" disabled={isLoading}>
              {isLoading ? "Deleting..." : "Delete"}
            </Button>
          </form>
        </Card.Footer>
      </Card.Root>
    </div>
  {/if}

  <!-- Bulk Delete Confirmation Modal -->
  {#if showBulkDeleteConfirm && rowsToDelete.length > 0}
    <div
      class="fixed inset-0 z-50 flex items-center justify-center bg-black/50 p-4"
      role="dialog"
      aria-modal="true"
    >
      <Card.Root class="w-full max-w-lg">
        <Card.Header>
          <Card.Title>
            {plural(rowsToDelete.length, ["Delete # record", "Delete # records"])}
          </Card.Title>
          <Card.Description>
            {plural(rowsToDelete.length, [
              "Are you sure you want to delete # selected record? This action cannot be undone.",
              "Are you sure you want to delete # selected records? This action cannot be undone.",
            ])}
          </Card.Description>
        </Card.Header>

        <Card.Content>
          <Alert.Root>
            <Alert.Title>Selected records</Alert.Title>
            <Alert.Description>
              <div class="max-h-48 space-y-2 overflow-y-auto text-sm">
                {#each rowsToDelete.slice(0, 5) as row (`${row.kind}-${row.data.id}`)}
                  <div
                    class="flex items-center justify-between border-b border-border py-1 last:border-b-0"
                  >
                    <div>
                      <div class="font-medium">
                        {entryCategoryName(row.kind)}
                      </div>
                      <div class="text-xs text-muted-foreground">
                        {formatRowTime(row)}
                      </div>
                    </div>
                    <div class="text-xs">
                      {getDeleteDescription(row)}
                    </div>
                  </div>
                {/each}
                {#if rowsToDelete.length > 5}
                  <div class="py-2 text-center text-xs text-muted-foreground">
                    ... and {rowsToDelete.length - 5} more records
                  </div>
                {/if}
              </div>
            </Alert.Description>
          </Alert.Root>
          {@render keepsRunningNote(rowsToDelete)}
        </Card.Content>

        <Card.Footer class="flex gap-3">
          <Button
            type="button"
            variant="secondary"
            class="flex-1"
            onclick={() => {
              showBulkDeleteConfirm = false;
              rowsToDelete = [];
            }}
            disabled={isLoading}
          >
            Cancel
          </Button>
          <Button
            type="button"
            variant="destructive"
            class="flex-1"
            disabled={isLoading}
            onclick={async () => {
              isLoading = true;
              try {
                const items = rowsToDelete.map((r) => ({ id: r.data.id!, kind: r.kind }));
                const result = await bulkDeleteEntries(items);
                if (result.success) {
                  toast.success(deletedText(result.deletedEntryIds.length));
                  showBulkDeleteConfirm = false;
                  rowsToDelete = [];
                  refreshData();
                } else {
                  const deletedIds = new Set(result.deletedEntryIds);
                  const failed = failedText(result.failedEntryIds?.length ?? 0);
                  toast.error(
                    deletedIds.size > 0 ? `${deletedText(deletedIds.size)} ${failed}` : failed
                  );
                  rowsToDelete = rowsToDelete.filter((r) => !deletedIds.has(r.data.id!));
                  refreshData();
                }
              } catch (error) {
                console.error("Bulk delete error:", error);
                toast.error("Failed to delete records");
              } finally {
                isLoading = false;
              }
            }}
          >
            {isLoading
              ? "Deleting..."
              : plural(rowsToDelete.length, ["Delete # Record", "Delete # Records"])}
          </Button>
        </Card.Footer>
      </Card.Root>
    </div>
  {/if}

  <!-- Edit Record Dialog -->
  <TreatmentEditDialog
    bind:open={editDialogOpen}
    record={editRecord}
    correlatedRecords={editCorrelatedRecords}
    isLoading={editLoading}
    historyParam={editHistoryParam}
    onClose={handleEditClose}
    onSave={handleEditSave}
    onDelete={editRecord?.data.id ? handleEditDelete : undefined}
  />
{/if}
