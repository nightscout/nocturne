<script lang="ts">
  import { AutoUpdateMode } from "@nocturne/api-client";
  import { formatDayTime } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    mode: AutoUpdateMode | string | undefined;
    nextCheckAt?: Date | string | null;
    checkIntervalSeconds?: number | null;
  }

  let { mode, nextCheckAt, checkIntervalSeconds }: Props = $props();

  const hours = $derived(
    checkIntervalSeconds ? Math.max(1, Math.round(checkIntervalSeconds / 3600)) : null
  );
  // A notice keeps the time it was sent with; once that time is past, it no longer says when.
  const upcoming = $derived(
    nextCheckAt && new Date(nextCheckAt).getTime() > Date.now() ? nextCheckAt : null
  );
</script>

{#if mode === AutoUpdateMode.Automatic && upcoming}
  Watchtower installs it automatically at about {formatDayTime(upcoming)}.
{:else if mode === AutoUpdateMode.Automatic && hours}
  {plural(hours, [
    "Watchtower installs it automatically in the next hour.",
    "Watchtower installs it automatically in the next # hours.",
  ])}
{:else if mode === AutoUpdateMode.Automatic}
  Watchtower installs it automatically.
{:else if mode === AutoUpdateMode.Detected && hours}
  {plural(hours, [
    "Watchtower is running. If it installs updates, it installs this one in the next hour.",
    "Watchtower is running. If it installs updates, it installs this one in the next # hours.",
  ])}
{:else if mode === AutoUpdateMode.Detected}
  Watchtower is running. If it installs updates, it installs this one automatically.
{:else if mode === AutoUpdateMode.MonitorOnly}
  Watchtower only reports updates. Install this update manually.
{:else}
  Install this update manually.
{/if}
