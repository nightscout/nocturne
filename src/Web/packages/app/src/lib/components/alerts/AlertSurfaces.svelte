<script lang="ts">
  import AlertBanner from "./AlertBanner.svelte";
  import CriticalAlertTakeover from "./CriticalAlertTakeover.svelte";
  import { pollActiveAlerts } from "./active-alerts-poll.svelte";
  import { soundWarningAlerts } from "./warning-alert-sound.svelte";

  const { belowHeader = false }: { belowHeader?: boolean } = $props();

  // One poll for both surfaces — they read the same query. Mounting the poll with the surfaces
  // keeps the two from drifting apart: a host that must not show them never starts it either.
  pollActiveAlerts();
  soundWarningAlerts();
</script>

<AlertBanner {belowHeader} />
<CriticalAlertTakeover />
