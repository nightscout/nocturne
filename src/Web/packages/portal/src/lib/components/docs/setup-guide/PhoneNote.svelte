<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { open } from "./open.js";
  import { phoneReason, type PhoneReason } from "./text.svelte.js";

  interface Props {
    reason: PhoneReason;
    /** What the phone does to the list or to an earlier answer. Missing when it is said already. */
    text?: string;
  }

  let { reason, text }: Props = $props();

  const uid = $props.id();
</script>

{#if text}<p id="{uid}-why">{text} {phoneReason(reason)}</p>{/if}
<!-- The plan can have two of these buttons, and the text says which phone each one is about. -->
<Button
  variant="link-underlined"
  size="inline"
  class="min-h-11"
  aria-describedby={text ? `${uid}-why` : undefined}
  onclick={() => open({ kind: "question", id: reason.about })}
>
  Change the phone
</Button>
