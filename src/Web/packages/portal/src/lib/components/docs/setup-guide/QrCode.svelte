<script lang="ts">
  import QRCode from "qrcode";
  import type { Snippet } from "svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import QrCode from "@lucide/svelte/icons/qr-code";

  interface Props {
    url: string;
    /** What stands before the button, in the same row. */
    children: Snippet;
  }

  let { url, children }: Props = $props();

  const uid = $props.id();
  let shown = $state(false);
  // Drawn in the browser: no other site sees the address.
  const image = $derived(shown ? QRCode.toDataURL(url, { width: 192, margin: 2 }) : undefined);
</script>

<!-- The code opens below the whole row, and both labels keep their room: nothing in the row moves. -->
<div class="flex flex-wrap items-start gap-2">
  {@render children()}
  <Button
    variant="ghost-muted"
    aria-expanded={shown}
    aria-controls="{uid}-code"
    onclick={() => (shown = !shown)}
  >
    <QrCode aria-hidden="true" />
    <span class="grid text-left *:[grid-area:1/1]">
      <span class={[shown && "invisible"]}>Open it on another device</span>
      <span class={[!shown && "invisible"]}>Hide the code</span>
    </span>
  </Button>
</div>
<div id="{uid}-code" class="print:hidden">
  {#if image}
    {#await image then src}
      <img
        {src}
        alt="A code with the address of this page"
        class="mt-3 aspect-square h-auto w-48 max-w-full rounded-lg"
      />
    {/await}
    <p class="mt-2 max-w-prose text-sm wrap-anywhere text-muted-foreground">
      Open the camera on the other device and point it at the code. It opens {url}
    </p>
  {/if}
</div>
