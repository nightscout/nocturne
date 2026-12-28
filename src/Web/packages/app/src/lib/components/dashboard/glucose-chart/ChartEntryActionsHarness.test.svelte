<script lang="ts">
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import ChartEntryActions from "./ChartEntryActions.svelte";
  import type { EntryRef } from "./engine/nearby-entries";
  import type { PointInspection } from "./engine/point-inspection.svelte";

  interface Props {
    inspection?: PointInspection;
    findNearby: (time: Date) => EntryRef[];
    onready: (openRecord: (id: string, time?: Date) => Promise<void>) => void;
    onstore?: (store: RealtimeStore) => void;
  }

  const closed = {
    timestamp: null,
    activeDialog: null,
    pickerOptions: [],
    bgCheckSummary: null,
    close: () => {},
  } as unknown as PointInspection;

  let { inspection = closed, findNearby, onready, onstore }: Props = $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  onstore?.(store);

  let actions: ChartEntryActions | undefined = $state();
  $effect(() => {
    if (actions) onready((id, time = new Date()) => actions!.openRecord(id, time));
  });
</script>

<ChartEntryActions bind:this={actions} {inspection} {findNearby} />
