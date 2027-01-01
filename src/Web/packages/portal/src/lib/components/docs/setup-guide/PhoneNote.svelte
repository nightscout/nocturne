<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { guide } from "./guide.svelte.js";
  import { open } from "./open.js";
  import { phoneReason, type PhoneReason } from "./text.svelte.js";
  import type { QuestionId } from "./types.js";

  interface Props {
    reason: PhoneReason;
    /** What the phone does to the list or to an earlier answer. */
    text: string;
    /** The question with this note, which the guide goes back to. */
    from?: QuestionId;
    /** For the description of the answers. */
    id?: string;
    /** There are two notes, and each has its own phone. */
    oneOfTwo?: boolean;
  }

  let { reason, text, from, id, oneOfTwo = false }: Props = $props();

  function change() {
    guide.returnTo = from;
    open({ kind: "question", id: reason.about });
  }
</script>

<p {id}>{phoneReason(reason)} {text}</p>
<Button variant="link-underlined" size="inline" class="min-h-11" onclick={change}>
  {#if !oneOfTwo}
    <span aria-hidden="true">Change this answer</span>
    <span class="sr-only">
      {#if reason.about === "phone"}
        Change this answer: which phone shows the readings
      {:else}
        Change this answer: which phone shows the glucose to the person who looks
      {/if}
    </span>
  {:else if reason.about === "phone"}
    Change the answer about the phone that shows the readings
  {:else}
    {reason.helps
      ? "Change the answer about the phone of that person"
      : "Change the answer about your own phone"}
  {/if}
</Button>
