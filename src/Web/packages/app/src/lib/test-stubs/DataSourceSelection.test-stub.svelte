<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import type { UploaderApp } from "@nocturne/api-client";

  let {
    onSelectConnector,
    onSelectUploader,
    planned,
  }: {
    onSelectConnector?: (id: string) => void;
    onSelectUploader?: (app: UploaderApp) => void;
    planned?: ReadonlySet<string>;
  } = $props();
</script>

<Button onclick={() => onSelectConnector?.("dexcom")}>Stub: choose dexcom</Button>
<Button onclick={() => onSelectConnector?.("glooko")}>Stub: choose glooko</Button>
<Button onclick={() => onSelectUploader?.({ id: "xdrip", name: "xDrip" })}>
  Stub: choose xdrip
</Button>
<p data-testid="stub-planned">{[...(planned ?? [])].join(" ")}</p>
