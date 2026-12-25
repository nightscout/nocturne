<script lang="ts">
  import { Now } from "#lib/hooks/now.svelte.js";
  import { serverTime } from "#lib/stores/current-glucose-status.svelte.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";
  import type { PillInfoItem } from "#lib/types/status-pills.js";
  import { reportedAge, withReportedAge } from "./reported-value.svelte";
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
  const reported = $derived(reportedAge(atMills, serverTime(now.current)));

  const info = $derived.by((): PillInfoItem[] => [
    {
      label: "Last report",
      value: atMills === null ? "Unknown" : `${formatMediumDateTime(atMills)} · ${reported.age}`,
    },
  ]);
</script>

<StatusPill value={withReportedAge(value, reported)} {label} {info} isStale={reported.isStale} />
