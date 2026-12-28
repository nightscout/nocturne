<script lang="ts">
  import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { loadEntryGroup, type EntryGroup } from "#lib/components/entries/entry-group.svelte.js";
  import { canLogEvents } from "#lib/components/entries/can-log-events.js";
  import type { PointInspection } from "./engine/point-inspection.svelte";
  import PointActionsDialog from "./dialogs/PointActionsDialog.svelte";

  interface Props {
    /** The chart's point inspection; its picker step is this component's dialog. */
    inspection?: PointInspection;
    /** The entries recorded near a time, as the chart's markers show them. */
    findNearby: (time: Date) => EntryRecord[];
  }

  let { inspection, findNearby }: Props = $props();

  const realtimeStore = getRealtimeStore();
  const canLog = $derived(canLogEvents());

  /** Set when a marker click found several entries; the dialog then lists only those. */
  let markerPick = $state<{ time: Date; entries: EntryRecord[] } | null>(null);

  const pickingPoint = $derived(inspection?.activeDialog === "picker");
  let actionsOpen = $derived(pickingPoint || markerPick != null);
  const pointTime = $derived(markerPick?.time ?? inspection?.timestamp ?? null);
  const inspectOptions = $derived(markerPick ? [] : (inspection?.pickerOptions ?? []));
  const bgCheck = $derived(markerPick ? null : (inspection?.bgCheckSummary ?? null));
  const entries = $derived.by(() => {
    if (markerPick) return markerPick.entries;
    if (pickingPoint && canLog && inspection?.timestamp) return findNearby(inspection.timestamp);
    return [];
  });

  let editEntry = $state<EntryRecord | null>(null);
  let correlatedRecords = $state<EntryRecord[]>([]);
  let newEntryMills = $state<number | undefined>(undefined);

  const entryEditDialog = lazyComponent(
    () => import("#lib/components/entries/EntryEditDialog.svelte")
  );

  function closeActions() {
    markerPick = null;
    // A dialog closing because an inspection view replaced it leaves that view open.
    if (inspection?.activeDialog === "picker") inspection.close();
  }

  function openEditor({ entry, correlated }: EntryGroup) {
    closeActions();
    editEntry = entry;
    newEntryMills = undefined;
    correlatedRecords = correlated;
    entryEditDialog.open = true;
  }

  /** Counts what the person opened, so that a late answer does not replace a newer dialog. */
  let opened = 0;

  async function load(entry: Parameters<typeof loadEntryGroup>[1]): Promise<EntryGroup | null> {
    const nth = ++opened;
    const group = await loadEntryGroup(realtimeStore, entry);
    return nth === opened ? group : null;
  }

  async function edit(entry: EntryRecord) {
    const group = await load(entry);
    if (group) openEditor(group);
  }

  function openNewEntry() {
    opened++;
    const at = pointTime?.getTime();
    closeActions();
    editEntry = null;
    correlatedRecords = [];
    newEntryMills = at;
    entryEditDialog.open = true;
  }

  function closeEditor() {
    entryEditDialog.open = false;
    editEntry = null;
    correlatedRecords = [];
    newEntryMills = undefined;
  }

  /**
   * Edits the entry behind a treatment marker, or, when other entries sit within the marker's
   * proximity, lists them all to choose from.
   */
  export async function editTreatment(treatmentId: string): Promise<void> {
    const held = realtimeStore.findEntryByTreatmentId(treatmentId);
    const group = await load(held ?? { treatmentId });
    if (!group) return;

    const { entry } = group;
    const time = new Date(entry.data.mills ?? 0);
    const others = findNearby(time).filter(({ data }) => data.id !== entry.data.id);

    if (others.length === 0) {
      openEditor(group);
    } else {
      markerPick = { time, entries: [entry, ...others] };
    }
  }
</script>

<PointActionsDialog
  bind:open={actionsOpen}
  timestamp={pointTime}
  {inspectOptions}
  {bgCheck}
  {entries}
  {canLog}
  onInspect={(type) => {
    markerPick = null;
    inspection?.selectDialog(type);
  }}
  onEdit={edit}
  onLog={openNewEntry}
  onClose={closeActions}
/>

{#if entryEditDialog.component}
  <entryEditDialog.component
    bind:open={entryEditDialog.open}
    entry={editEntry}
    {correlatedRecords}
    initialMills={newEntryMills}
    onClose={closeEditor}
  />
{/if}
