<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import type { UploaderApp } from "@nocturne/api-client";

  let {
    onSelectConnector,
    onSelectUploader,
    onSkip,
    planned,
  }: {
    onSelectConnector?: (id: string) => void;
    onSelectUploader?: (app: UploaderApp) => void;
    onSkip?: () => void;
    planned?: ReadonlySet<string>;
  } = $props();
</script>

<Button onclick={() => onSelectConnector?.("dexcom")}>Stub: choose dexcom</Button>
<Button onclick={() => onSelectConnector?.("glooko")}>Stub: choose glooko</Button>
<Button onclick={() => onSelectUploader?.({ id: "xdrip", name: "xDrip" })}>
  Stub: choose xdrip
</Button>
<Button onclick={() => onSkip?.()}>Stub: skip</Button>
<p data-testid="stub-planned">{[...(planned ?? [])].join(" ")}</p>
