<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";

  let {
    startError,
    onResult,
    onSettled,
  }: {
    startError?: string;
    onResult?: (result: "complete") => void;
    onSettled?: () => void;
  } = $props();
</script>

<p data-testid="start-error">{startError ?? ""}</p>
<Button
  onclick={() => {
    onResult?.("complete");
    onSettled?.();
  }}
>
  Stub: settle
</Button>
