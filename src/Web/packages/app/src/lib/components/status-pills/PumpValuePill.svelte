<script lang="ts">
  import { PUMP_SYNC_STALE_MS } from "@nocturne/charts/core";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { serverTime } from "#lib/stores/current-glucose-status.svelte.js";
  import { formatMediumDateTime, relativeAge } from "#lib/utils/formatting.js";
  import type { PillInfoItem } from "#lib/types/status-pills.js";
  import StatusPill from "./StatusPill.svelte";

  interface PumpValuePillProps {
    /** The last known value of the pump, with its unit. */
    value: string;
    label: string;
    /** When the value was true, null when that is not known. */
    atMills: number | null;
  }

  let { value, label, atMills }: PumpValuePillProps = $props();

  const now = new Now();
  const at = $derived(serverTime(now.current));
  const isStale = $derived(atMills === null || at - atMills > PUMP_SYNC_STALE_MS);
  const age = $derived(relativeAge(atMills, { now: at, fallback: "age unknown" }));

  const info = $derived.by((): PillInfoItem[] => [
    {
      label: "Last report",
      value: atMills === null ? "Unknown" : `${formatMediumDateTime(atMills)} · ${age}`,
    },
  ]);
</script>

<StatusPill value={isStale ? `${value} · ${age}` : value} {label} {info} {isStale} />
