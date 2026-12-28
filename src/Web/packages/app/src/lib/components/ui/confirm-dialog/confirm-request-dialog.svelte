<!--
  @component
  Shows the question a handler asked with `request.ask()`. For a dialog with content or a state of its
  own, use `ConfirmDialog`.
-->
<script lang="ts">
  import { onDestroy } from "svelte";
  import ConfirmDialog from "./confirm-dialog.svelte";
  import type { ConfirmRequest } from "./confirm-request.svelte.js";

  let { request }: { request: ConfirmRequest } = $props();

  onDestroy(() => request.settle(false));
</script>

{#snippet description()}
  {request.question?.description}
{/snippet}

<ConfirmDialog
  open={request.open}
  onOpenChange={(open) => {
    if (!open) request.settle(false);
  }}
  title={request.question?.title ?? ""}
  description={request.question?.description ? description : undefined}
  confirmLabel={request.question?.confirmLabel}
  destructive={request.question?.destructive}
  onConfirm={() => request.settle(true)}
/>
