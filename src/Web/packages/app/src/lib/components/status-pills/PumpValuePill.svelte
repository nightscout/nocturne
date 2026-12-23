<script lang="ts">
  import { PUMP_SYNC_STALE_MS } from "@nocturne/charts/core";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { serverTime } from "#lib/stores/current-glucose-status.svelte.js";
  import { formatMediumDateTime, relativeAge } from "#lib/utils/formatting.js";
  import type { PillInfoItem } from "#lib/types/status-pills.js";
  import StatusPill from "./StatusPill.svelte";

  interface PumpValuePillProps {
    /** The value the pump last reported, with its unit. */
    value: string;
    label: string;
    /** When the pump last reported, null when that is not known. */
    lastSyncMills: number | null;
  }

  let { value, label, lastSyncMills }: PumpValuePillProps = $props();

  const now = new Now();
  const at = $derived(serverTime(now.current));
  const isStale = $derived(lastSyncMills === null || at - lastSyncMills > PUMP_SYNC_STALE_MS);
  const age = $derived(relativeAge(lastSyncMills, { now: at, fallback: "age unknown" }));

  const info = $derived.by((): PillInfoItem[] => [
    {
      label: "Last pump sync",
      value: lastSyncMills === null ? "Unknown" : `${formatMediumDateTime(lastSyncMills)} · ${age}`,
    },
  ]);
</script>

<StatusPill value={isStale ? `${value} · ${age}` : value} {label} {info} {isStale} />
