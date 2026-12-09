<script lang="ts">
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import ConnectorDetailsDialog from "./ConnectorDetailsDialog.svelte";
  import type { ConnectorCapabilities } from "@nocturne/api-client";
  import type { SyncRequestInput } from "@nocturne/api-client/schemas";
  import type { ConnectorStatusWithDescription } from "./ConnectorDetailsDialog.svelte";

  interface Props {
    open?: boolean;
    selectedConnector: ConnectorStatusWithDescription | null;
    selectedConnectorCapabilities: ConnectorCapabilities | null;
    manualSyncRunning?: boolean;
    onSync?: (connectorId: string, request: SyncRequestInput) => void;
  }

  let {
    open = $bindable(false),
    selectedConnector,
    selectedConnectorCapabilities,
    manualSyncRunning = false,
    onSync = () => {},
  }: Props = $props();
</script>

<Tooltip.Provider>
  <ConnectorDetailsDialog
    bind:open
    {selectedConnector}
    {selectedConnectorCapabilities}
    {manualSyncRunning}
    {onSync}
  />
</Tooltip.Provider>
