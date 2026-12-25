<script lang="ts">
  import { onMount } from "svelte";
  import { getActiveDataSources } from "#lib/api/generated/services.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import CheckCircle from "@lucide/svelte/icons/circle-check-big";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";

  interface Props {
    name: string;
    /** The `sourceType` of the records to wait for. */
    sourceType: string;
  }

  let { name, sourceType }: Props = $props();

  type ConnectionState = "waiting" | "connected" | "timeout";
  let connectionState = $state<ConnectionState>("waiting");
  let pollStartTime = Date.now();
  const POLL_INTERVAL_MS = 10_000;
  const POLL_TIMEOUT_MS = 60_000;

  const dataSourcesQuery = getActiveDataSources();

  async function checkStatus() {
    try {
      await dataSourcesQuery.refresh();
      const sources = dataSourcesQuery.current ?? [];
      if (sources.some((source) => source.sourceType?.toLowerCase() === sourceType)) {
        connectionState = "connected";
        return;
      }
      if (Date.now() - pollStartTime > POLL_TIMEOUT_MS) {
        connectionState = "timeout";
      }
    } catch (err) {
      console.warn("[WaitForData] Data source poll failed:", err);
    }
  }

  export function restart() {
    connectionState = "waiting";
    pollStartTime = Date.now();
    void checkStatus();
  }

  onMount(restart);

  refreshOnVisible(
    () => void checkStatus(),
    POLL_INTERVAL_MS,
    () => connectionState === "waiting"
  );
</script>

{#if connectionState === "waiting"}
  <div
    data-waiting-for-data
    role="status"
    aria-live="polite"
    aria-atomic="true"
    class="bg-muted text-muted-foreground flex items-center gap-2 rounded p-3 text-sm"
  >
    <Loader2 class="h-4 w-4 animate-spin" />
    Waiting for data from {name}...
  </div>
{:else if connectionState === "connected"}
  <div
    role="status"
    aria-live="polite"
    aria-atomic="true"
    class="flex items-center gap-2 rounded bg-success/10 p-3 text-sm text-success"
  >
    <CheckCircle class="h-4 w-4" />
    Connected. Data is flowing from {name}.
  </div>
{:else if connectionState === "timeout"}
  <div
    role="status"
    aria-live="polite"
    aria-atomic="true"
    class="bg-muted space-y-2 rounded p-3 text-sm"
  >
    <p>No data from {name} yet. This is normal when {name} has no new reading.</p>
    <Button variant="outline" size="sm" onclick={restart}>Check now</Button>
  </div>
{/if}
