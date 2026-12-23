<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";

  let { onComplete, onAttempt }: { onComplete?: () => void; onAttempt?: () => void } = $props();
</script>

<Button onclick={() => onAttempt?.()}>Stub: attempt</Button>
<Button onclick={() => onComplete?.()}>Stub: account made</Button>
