<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { open } from "./open.js";
  import { phoneReason, type PhoneReason } from "./text.svelte.js";

  interface Props {
    reason: PhoneReason;
    /** What the phone does to the list or to an earlier answer. */
    text: string;
  }

  let { reason, text }: Props = $props();
</script>

<p>{text} {phoneReason(reason)}</p>
<Button
  variant="subtle"
  size="inline"
  class="min-h-11"
  onclick={() => open({ kind: "question", id: reason.about })}
>
  Change the phone
</Button>
