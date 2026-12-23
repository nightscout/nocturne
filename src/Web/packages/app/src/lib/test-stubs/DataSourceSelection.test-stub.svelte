<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import type { UploaderApp } from "@nocturne/api-client";

  let {
    onSelectConnector,
    onSelectUploader,
  }: {
    onSelectConnector?: (id: string) => void;
    onSelectUploader?: (app: UploaderApp) => void;
  } = $props();
</script>

<Button onclick={() => onSelectConnector?.("dexcom")}>Stub: choose dexcom</Button>
<Button onclick={() => onSelectUploader?.({ id: "xdrip", name: "xDrip" })}>
  Stub: choose xdrip
</Button>
