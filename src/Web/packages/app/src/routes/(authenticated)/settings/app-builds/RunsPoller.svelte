<script lang="ts">
  import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";

  interface Props {
    refresh: () => void;
    intervalMs: number;
  }

  let { refresh, intervalMs }: Props = $props();

  // The interval is fixed for the poller's life; it is mounted only while there is something to watch.
  // svelte-ignore state_referenced_locally
  refreshOnVisible(() => refresh(), intervalMs);
</script>
