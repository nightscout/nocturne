<!-- The critical takeover beside a sheet that is already open, as the phone's sidebar can be. -->
<script lang="ts">
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import CriticalAlertTakeover from "./CriticalAlertTakeover.svelte";

  let { sheetOpen = true }: { sheetOpen?: boolean } = $props();
</script>

<Sheet.Root open={sheetOpen}>
  <Sheet.Content>
    <Sheet.Title>Sidebar</Sheet.Title>
  </Sheet.Content>
</Sheet.Root>
<CriticalAlertTakeover />
