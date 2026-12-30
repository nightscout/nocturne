<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import Copy from "@lucide/svelte/icons/copy";
  import { Button } from "@nocturne/ui/ui/button";
  import { copyToClipboard } from "@nocturne/ui/utils";

  interface Props {
    label: string;
    text: string;
  }

  let { label, text }: Props = $props();

  const uid = $props.id();
  let result = $state<{ text: string; worked: boolean }>();
  // An answer about an address that changed since then is not about this one.
  const shown = $derived(result?.text === text ? result : undefined);

  async function copy() {
    const copied = text;
    result = { text: copied, worked: await copyToClipboard(copied) };
  }
</script>

<div class="rounded-lg border border-border p-4">
  <p id="{uid}-label" class="text-sm text-muted-foreground">{label}</p>
  <div class="mt-1 flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
    <code class="min-w-0 text-base wrap-anywhere">{text}</code>
    <Button variant="outline" class="min-h-11" aria-describedby="{uid}-label" onclick={copy}>
      {#if shown?.worked}
        <Check aria-hidden="true" />
        Copied
      {:else}
        <Copy aria-hidden="true" />
        Copy
      {/if}
    </Button>
  </div>
  <p class="text-sm text-muted-foreground" aria-live="polite">
    {#if shown && !shown.worked}
      The browser did not copy it. Select the address and copy it yourself.
    {:else if shown}
      <span class="sr-only">The address is copied.</span>
    {/if}
  </p>
</div>
