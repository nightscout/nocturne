<script lang="ts">
  import { Key } from "@nocturne/ui/keys";
  import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import { entryCategoryName } from "#lib/constants/entry-category-labels.svelte.js";
  import { ENTRY_CATEGORIES } from "#lib/constants/entry-categories.js";
  import {
    Card,
    CardAction,
    CardContent,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import {
    EmptyState,
    NotAvailable,
    ReadFailed,
    ReadGapNote,
    ReadPending,
  } from "#lib/components/shared/index.js";
  import { time } from "#lib/utils/formatting.js";
  import { entryDetails, entryLabel } from "#lib/utils/entry-summary.svelte.js";
  import { canWriteEntryKind } from "#lib/components/entries/can-log-events.js";
  import { loadEntryGroup } from "#lib/components/entries/entry-group.svelte.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { DAY_MS } from "#lib/stores/initial-reads.js";

  interface ComponentProps {
    entries?: EntryRecord[];
    maxEntries?: number;
    title?: string;
    subtitle?: string;
  }

  let {
    entries,
    maxEntries = 5,
    title = "Recent treatments",
    subtitle = "Last 24 hours",
  }: ComponentProps = $props();

  const LISTS = [
    "boluses",
    "carbIntakes",
    "bgChecks",
    "notes",
    "deviceEvents",
    "basalInjections",
  ] as const;
  const LIST_CATEGORIES = {
    boluses: "bolus",
    carbIntakes: "carbs",
    bgChecks: "bgCheck",
    notes: "note",
    deviceEvents: "deviceEvent",
    basalInjections: "basalInjection",
  } as const;

  const realtimeStore = getRealtimeStore();

  const displayEntries = $derived((entries ?? realtimeStore.recentEntries).slice(0, maxEntries));

  // A full card lists nothing older than its last row, so an earlier gap hides nothing from it.
  const listedSince = $derived(
    displayEntries.length < maxEntries
      ? realtimeStore.nowMinute - DAY_MS
      : (displayEntries.at(-1)?.data.mills ?? 0)
  );
  const lacksEntries = $derived(!entries && realtimeStore.lacksRowsSince(listedSince, ...LISTS));

  const refused = $derived(entries ? [] : LISTS.filter((list) => realtimeStore.readRefused(list)));

  let selectedEntry = $state<EntryRecord | null>(null);
  let correlatedRecords = $state<EntryRecord[]>([]);
  const entryEditDialog = lazyComponent(
    () => import("#lib/components/entries/EntryEditDialog.svelte")
  );
  const detailsDialog = lazyComponent(
    () => import("./glucose-chart/dialogs/TreatmentInspectionDialog.svelte")
  );

  let clicks = 0;

  async function handleEntryClick(clicked: EntryRecord) {
    const nth = ++clicks;
    const group = await loadEntryGroup(realtimeStore, clicked);
    if (!group || nth !== clicks) return;
    selectedEntry = group.entry;
    correlatedRecords = group.correlated;
    (canWriteEntryKind(group.entry.kind) ? entryEditDialog : detailsDialog).open = true;
  }
</script>

<Card class="@container">
  <svelte:boundary>
    {#snippet pending()}
      <div class="flex items-center justify-center h-full">
        <div class="animate-spin rounded-full h-8 w-8 border-b-2 border-foreground"></div>
      </div>
    {/snippet}
    {#snippet failed(_error)}
      <p class="text-destructive text-center">Error loading recent entries.</p>
    {/snippet}
    <CardHeader class="px-3 @md:px-6">
      <CardTitle>{title}</CardTitle>
      <p class="text-sm text-muted-foreground">{subtitle}</p>
      {#if lacksEntries && displayEntries.length > 0}
        <CardAction><ReadGapNote /></CardAction>
      {/if}
    </CardHeader>
    <CardContent class="px-3 @md:px-6">
      {#if displayEntries.length > 0}
        <ul class="m-0 list-none divide-y divide-border p-0">
          {#each displayEntries as entry, i (entry.data.id ?? `${entry.data.mills}-${i}`)}
            {@const category = ENTRY_CATEGORIES[entry.kind]}
            <li>
              <div
                class="-mx-2 flex cursor-pointer items-center justify-between rounded-md px-2 py-2.5 transition-colors hover:bg-accent/50"
                onclick={() => handleEntryClick(entry)}
                role="button"
                tabindex="0"
                onkeydown={(e) => {
                  if (e.key === Key.Enter || e.key === Key.Space) {
                    e.preventDefault();
                    handleEntryClick(entry);
                  }
                }}
              >
                <div class="flex items-center gap-2 @md:gap-3">
                  <Badge variant={category.badge}>
                    {entryCategoryName(entry.kind)}
                  </Badge>
                  <div>
                    <div class="font-medium">
                      {entryLabel(entry)}
                      {#if entryDetails(entry)}
                        <span class="text-muted-foreground">- {entryDetails(entry)}</span>
                      {/if}
                    </div>
                    <div class="text-sm text-muted-foreground">
                      {time(entry.data.mills!)}
                    </div>
                  </div>
                </div>
                <div class="text-sm text-muted-foreground">
                  {entry.data.dataSource || ""}
                </div>
              </div>
            </li>
          {/each}
        </ul>
      {:else if refused.length === LISTS.length}
        <NotAvailable />
      {:else if !entries && realtimeStore.readFailed(...LISTS)}
        <ReadFailed compact message="Could not load the recent entries." />
      {:else if !entries && realtimeStore.awaitsFirstRead(...LISTS)}
        <ReadPending />
      {:else}
        <EmptyState art="clock" size="compact" title="No recent entries" />
      {/if}
      {#if refused.length > 0 && refused.length < LISTS.length}
        <NotAvailable
          class="pb-0"
          parts={refused.map((list) => entryCategoryName(LIST_CATEGORIES[list]))}
        />
      {/if}
    </CardContent>
  </svelte:boundary>
</Card>

{#if detailsDialog.component && selectedEntry}
  <detailsDialog.component
    bind:open={detailsDialog.open}
    timestamp={new Date(selectedEntry.data.mills ?? 0)}
    entry={selectedEntry}
    {correlatedRecords}
    onClose={() => (detailsDialog.open = false)}
  />
{/if}

{#if entryEditDialog.component}
  <entryEditDialog.component
    bind:open={entryEditDialog.open}
    entry={selectedEntry}
    {correlatedRecords}
    onClose={() => {
      entryEditDialog.open = false;
      selectedEntry = null;
      correlatedRecords = [];
    }}
  />
{/if}
