<script lang="ts">
  import Copy from "@lucide/svelte/icons/copy";
  import Check from "@lucide/svelte/icons/check";
  import X from "@lucide/svelte/icons/x";
  import { Button } from "@nocturne/ui/ui/button";
  import { copyToClipboard } from "@nocturne/ui/utils";
  import { installStepBefore, track } from "#lib/analytics.js";

  interface Props {
    text: string;
    label?: string;
    /** What was copied. Only the kind is reported, never the text itself. */
    kind?: "code" | "password";
    /** Shows a word beside the icon, in a button that is large enough for a finger. */
    labeled?: boolean;
  }

  let { text, label = "Copy to clipboard", kind = "code", labeled = false }: Props = $props();

  let copied = $state(false);
  let failed = $state(false);
  let timer: ReturnType<typeof setTimeout> | undefined;

  async function copy(event: MouseEvent) {
    // Read before the await: the handler's event no longer has a currentTarget after it.
    const button = event.currentTarget instanceof Element ? event.currentTarget : undefined;
    if (!(await copyToClipboard(text))) {
      failed = true;
      return;
    }
    failed = false;
    copied = true;
    const step = button && installStepBefore(button);
    track("Docs Copy", step ? { kind, step } : { kind });
    if (timer !== undefined) clearTimeout(timer);
    timer = setTimeout(() => {
      copied = false;
      timer = undefined;
    }, 2000);
  }
</script>

<Button
  variant={labeled ? "outline" : "ghost-muted"}
  size={labeled ? "default" : "icon-xs"}
  class={labeled ? "min-h-11" : ""}
  onclick={copy}
  aria-label={
    labeled
      ? undefined
      : copied
        ? "Copied"
        : failed
          ? "Copy failed. Select the text and copy it manually"
          : label
  }
>
  {#if copied}
    <Check class="size-4 text-success" />
  {:else if failed}
    <X class="size-4 text-destructive" />
  {:else}
    <Copy class="size-4" />
  {/if}
  {#if labeled}
    {copied ? "Copied" : failed ? "Could not copy. Select the text." : "Copy"}
  {/if}
</Button>
