<script lang="ts">
  import { untrack } from "svelte";
  import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
  import { getEntries } from "#lib/api/entries.remote.js";
  import { fresh } from "#lib/api/fresh-query.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { loadEntryGroup, type EntryGroup } from "#lib/components/entries/entry-group.svelte.js";
  import { canLogEvents, canWriteEntryKind } from "#lib/components/entries/can-log-events.js";
  import type { EntryRef } from "./engine/nearby-entries";
  import type { PointInspection } from "./engine/point-inspection.svelte";
  import PointActionsDialog, { type EntriesRead } from "./dialogs/PointActionsDialog.svelte";

  interface Props {
    /** The chart's point inspection; its picker step is this component's dialog. */
    inspection: PointInspection;
    /** The records near a time, as the chart's markers show them. */
    findNearby: (time: Date) => EntryRef[];
  }

  interface EntriesAnswer {
    entries: EntryRecord[];
    read: EntriesRead;
  }

  let { inspection, findNearby }: Props = $props();

  const PENDING: EntriesAnswer = { entries: [], read: "pending" };

  const realtimeStore = getRealtimeStore();
  const canLog = $derived(canLogEvents());

  /** Set when a marker click found several entries; the dialog then lists only those. */
  let markerPick = $state<(EntriesAnswer & { time: Date }) | null>(null);

  const pickingPoint = $derived(inspection.activeDialog === "picker");
  let actionsOpen = $derived(pickingPoint || markerPick != null);
  const pointTime = $derived(markerPick?.time ?? inspection.timestamp ?? null);
  const inspectOptions = $derived(markerPick ? [] : (inspection.pickerOptions ?? []));
  const bgCheck = $derived(markerPick ? null : (inspection.bgCheckSummary ?? null));

  const held = ({ id }: EntryRef) => realtimeStore.findEntryById(id);

  const pointRefs = $derived(
    !markerPick && pickingPoint && canLog && inspection.timestamp
      ? findNearby(inspection.timestamp)
      : []
  );
  // The store holds a day, and the chart shows more.
  const unheldRefs = $derived(pointRefs.filter((ref) => !held(ref)));
  const unheldKey = $derived(unheldRefs.map(({ kind, id }) => `${kind} ${id}`).join());
  let pointRead = $state.raw(PENDING);

  // Read on each opening, not from a query's `current`: that keeps an old answer, or an error, for
  // as long as the browser keeps the query.
  $effect(() => {
    void [inspection.timestamp, unheldKey];
    let replaced = false;
    pointRead = PENDING;
    void untrack(() => readEntries(unheldRefs)).then((read) => {
      if (!replaced) pointRead = read;
    });
    return () => {
      replaced = true;
    };
  });

  const entries = $derived(markerPick?.entries ?? inOrder(pointRefs, pointRead.entries));
  const entriesRead = $derived(
    markerPick?.read ?? (unheldRefs.length > 0 ? pointRead.read : "loaded")
  );

  function inOrder(refs: EntryRef[], read: EntryRecord[]): EntryRecord[] {
    return refs.flatMap((ref) => held(ref) ?? read.find(({ data }) => data.id === ref.id) ?? []);
  }

  /** The records from the store, and from the server those it does not hold. */
  async function readEntries(refs: EntryRef[]): Promise<EntriesAnswer> {
    const missing = refs.filter((ref) => !held(ref));
    try {
      const older = missing.length > 0 ? await fresh(getEntries({ refs: missing })) : [];
      return { entries: inOrder(refs, older), read: "loaded" };
    } catch (err) {
      console.error("Failed to load the entries near a marker:", err);
      return { entries: inOrder(refs, []), read: "failed" };
    }
  }

  let editEntry = $state<EntryRecord | null>(null);
  let correlatedRecords = $state<EntryRecord[]>([]);
  let newEntryMills = $state<number | undefined>(undefined);

  const entryEditDialog = lazyComponent(
    () => import("#lib/components/entries/EntryEditDialog.svelte")
  );

  const timeOf = ({ data }: EntryRecord) => new Date(data.mills ?? 0);

  function closeActions() {
    opened++;
    markerPick = null;
    // A dialog closing because an inspection view replaced it leaves that view open.
    if (inspection.activeDialog === "picker") inspection.close();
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

  /** Whether the person opened and closed nothing since the call. */
  function startOpening(): () => boolean {
    const nth = ++opened;
    const inspected = inspection.timestamp;
    return () => nth === opened && inspected === inspection.timestamp;
  }

  /** Opens the editor, or the details for a person who may not change the entry. */
  function show(group: EntryGroup) {
    if (canWriteEntryKind(group.entry.kind)) {
      openEditor(group);
    } else {
      markerPick = null;
      inspection.inspectEntry(group, timeOf(group.entry));
    }
  }

  /** The entry as it is stored now, with its group. */
  const loadStored = (id: string) =>
    loadEntryGroup(realtimeStore, realtimeStore.findEntryById(id) ?? { id });

  async function open(entry: EntryRecord) {
    const current = startOpening();
    const group = await loadStored(entry.data.id ?? "");
    if (group && current()) show(group);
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
   * Opens the entry behind a treatment marker, or, when other entries sit within the marker's
   * proximity, lists them all to choose from.
   */
  export async function openRecord(id: string): Promise<void> {
    const current = startOpening();
    const group = await loadStored(id);
    if (!group || !current()) return;

    const { entry } = group;
    const time = timeOf(entry);
    const others = await readEntries(findNearby(time).filter((ref) => ref.id !== entry.data.id));
    if (!current()) return;

    if (others.entries.length === 0 && others.read === "loaded") {
      show(group);
    } else {
      markerPick = { time, entries: [entry, ...others.entries], read: others.read };
    }
  }
</script>

<PointActionsDialog
  bind:open={actionsOpen}
  timestamp={pointTime}
  {inspectOptions}
  {bgCheck}
  {entries}
  {entriesRead}
  editable={entries.every(({ kind }) => canWriteEntryKind(kind))}
  {canLog}
  onInspect={(type) => {
    opened++;
    markerPick = null;
    inspection.selectDialog(type);
  }}
  onPick={open}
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
