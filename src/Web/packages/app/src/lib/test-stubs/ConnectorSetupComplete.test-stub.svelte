<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";

  let { connectorId, onComplete }: { connectorId?: string; onComplete?: () => void } = $props();
</script>

<p data-testid="connector-id">{connectorId}</p>
<Button onclick={() => onComplete?.()}>Stub: connector saved</Button>
