<script lang="ts" module>
  import { TreatmentDeleter, TreatmentRecordKind, type DeletedTreatment } from "#lib/api/index.js";
  import type { LogRecord } from "#lib/constants/entry-categories.js";
  import type { RestorableKind } from "#lib/components/entries/entry-deletion.svelte.js";

  /** The backend's name for each kind. */
  const RECORD_KIND: Record<RestorableKind, TreatmentRecordKind> = {
    bolus: TreatmentRecordKind.Bolus,
    carbs: TreatmentRecordKind.Carbs,
    bgCheck: TreatmentRecordKind.BgCheck,
    note: TreatmentRecordKind.Note,
    deviceEvent: TreatmentRecordKind.DeviceEvent,
    basalInjection: TreatmentRecordKind.BasalInjection,
    tempBasal: TreatmentRecordKind.TempBasal,
    override: TreatmentRecordKind.Override,
    temporaryTarget: TreatmentRecordKind.TemporaryTarget,
  };

  /** The deleted record as the log lists it, or null for a temp basal, which the log does not list. */
  function logRecordOf(deleted: DeletedTreatment): LogRecord | null {
    if (deleted.bolus) return { kind: "bolus", data: deleted.bolus };
    if (deleted.carbs) return { kind: "carbs", data: deleted.carbs };
    if (deleted.bgCheck) return { kind: "bgCheck", data: deleted.bgCheck };
    if (deleted.note) return { kind: "note", data: deleted.note };
    if (deleted.deviceEvent) return { kind: "deviceEvent", data: deleted.deviceEvent };
    if (deleted.basalInjection) return { kind: "basalInjection", data: deleted.basalInjection };
    if (!deleted.span) return null;
    return {
      kind: deleted.kind === TreatmentRecordKind.Override ? "override" : "temporaryTarget",
      data: deleted.span,
    };
  }

  const PAGE_SIZE = 50;
</script>

<script lang="ts">
  import { SvelteSet } from "svelte/reactivity";
  import RotateCcw from "@lucide/svelte/icons/rotate-ccw";
  import { getDeleted } from "#lib/api/generated/treatmentLogs.generated.remote.js";
  import { restorableKinds } from "#lib/components/entries/can-log-events.js";
  import {
    amountOf,
    restore,
    type LoggedRecord,
  } from "#lib/components/entries/entry-deletion.svelte.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import ReadFailed from "#lib/components/shared/ReadFailed.svelte";
  import { recordMills } from "#lib/constants/entry-categories.js";
  import { entryCategoryName } from "#lib/constants/entry-category-labels.svelte.js";
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { recordValue } from "#lib/utils/entry-summary.svelte.js";
  import { formatInsulinDisplay, formatMediumDateTime } from "#lib/utils/formatting.js";

  const realtimeStore = tryGetRealtimeStore();
  const zone = getRecordZone();
  const kinds = $derived(restorableKinds());

  let filter = $state<RestorableKind | "all">("all");
  let limit = $state(PAGE_SIZE);
  const deleted = $derived(
    getDeleted({ limit, kind: filter === "all" ? undefined : RECORD_KIND[filter] })
  );

  // A larger limit is a new query, so the rows already read stay while it loads. It doubles, so a
  // delete of a whole source is passed in a few steps.
  let shown = $state.raw<Awaited<typeof deleted>>();
  $effect.pre(() => {
    if (deleted.current) shown = deleted.current;
  });

  const restoring = new SvelteSet<string>();

  function kindName(kind: RestorableKind): string {
    return kind === "tempBasal" ? "Temp basals" : entryCategoryName(kind);
  }

  interface Row {
    entry: LoggedRecord;
    value: string;
    at: number | undefined;
  }

  function rowOf(record: DeletedTreatment): Row {
    const logged = logRecordOf(record);
    const id = record.id ?? "";
    if (logged) {
      return {
        entry: { kind: logged.kind, id, amount: amountOf(logged) },
        value: recordValue(logged),
        at: recordMills(logged),
      };
    }
    const rate = record.tempBasal?.rate;
    return {
      entry: { kind: "tempBasal", id },
      value: rate == null ? "No rate" : `${formatInsulinDisplay(rate)} U/h`,
      at: record.tempBasal?.startMills,
    };
  }

  function deletedText({ deletedAt, deletedBy, deletedByName }: DeletedTreatment): string {
    const time = formatMediumDateTime(deletedAt, zone.current);
    if (deletedByName) return `Deleted ${time} by ${deletedByName}`;
    if (deletedBy === TreatmentDeleter.App) return `Deleted ${time} by an app`;
    if (deletedBy === TreatmentDeleter.Person) return `Deleted ${time} by a person`;
    return `Deleted ${time}`;
  }

  function setFilter(value: string) {
    filter = kinds.find((kind) => kind === value) ?? "all";
    limit = PAGE_SIZE;
    shown = undefined;
  }

  async function restoreRow(entry: LoggedRecord) {
    restoring.add(entry.id);
    try {
      await restore([entry], realtimeStore);
    } finally {
      restoring.delete(entry.id);
    }
  }
</script>

<Card.Root>
  <Card.Header>
    <Card.Title>Deleted records</Card.Title>
    <Card.Description>
      <p>
        This list shows what people and apps deleted, the latest delete first. The date range of
        this page does not apply here.
      </p>
      <p class="mt-1">
        Records that Nocturne or a connector removed are not in this list. A record that an app
        marked as not valid can also be missing. A temp basal that you restore shows on the
        dashboard chart, not in the treatment log.
      </p>
    </Card.Description>
  </Card.Header>
  <Card.Content class="space-y-4">
    <Select.Root type="single" value={filter} onValueChange={setFilter}>
      <Select.Trigger class="w-56" aria-label="Type of record">
        {filter === "all" ? "All types" : kindName(filter)}
      </Select.Trigger>
      <Select.Content>
        <Select.Item value="all" label="All types" />
        {#each kinds as kind (kind)}
          <Select.Item value={kind} label={kindName(kind)} />
        {/each}
      </Select.Content>
    </Select.Root>

    {#if deleted.error}
      <ReadFailed compact message="Could not load the deleted records." />
      <Button variant="outline" class="w-full" onclick={() => deleted.refresh()}>Try again</Button>
    {/if}
    {#if !shown}
      {#if !deleted.error}
        <p role="status" class="py-10 text-center text-sm text-muted-foreground">Loading...</p>
      {/if}
    {:else}
      <ul class="divide-y divide-border">
        {#each shown.records ?? [] as record (record.id)}
          {@const { entry, value, at } = rowOf(record)}
          <li class="flex items-center justify-between gap-3 py-3">
            <div class="min-w-0">
              <p class="text-sm font-medium break-words">{kindName(entry.kind)} · {value}</p>
              <p class="text-sm text-muted-foreground">{formatMediumDateTime(at, zone.current)}</p>
              <p class="text-xs text-muted-foreground">{deletedText(record)}</p>
            </div>
            <Button
              variant="outline"
              size="sm"
              aria-label={`Restore ${kindName(entry.kind)}, ${value}`}
              disabled={restoring.has(entry.id)}
              onclick={() => restoreRow(entry)}
            >
              <RotateCcw class="mr-1 h-4 w-4" />
              Restore
            </Button>
          </li>
        {:else}
          <li class="py-10 text-center text-sm text-muted-foreground">No deleted records.</li>
        {/each}
      </ul>
      {#if shown.hasMore}
        <Button
          variant="outline"
          class="w-full"
          disabled={deleted.loading}
          onclick={() => (limit *= 2)}
        >
          Show older deletes
        </Button>
      {/if}
    {/if}
  </Card.Content>
</Card.Root>
