<script lang="ts">
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import type { Message } from "#lib/hooks/message-state.svelte.js";
  import SuccessBanner from "./SuccessBanner.svelte";

  /** Shows the message a `createMessageState` holds: nothing for none, a confirmation or an error. */
  let { message }: { message: Message | null } = $props();
</script>

{#if message?.kind === "error"}
  <div
    role="alert"
    class="flex items-start gap-3 rounded-md border border-destructive/20 bg-destructive/5 p-3"
  >
    <AlertTriangle class="mt-0.5 h-4 w-4 shrink-0 text-destructive" />
    <p class="text-sm text-destructive">{message.text}</p>
  </div>
{:else if message}
  <SuccessBanner wash={message.wash} icon={message.icon}>{message.text}</SuccessBanner>
{/if}
