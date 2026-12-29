<script lang="ts">
  import QRCode from "qrcode";
  import { Button } from "@nocturne/ui/ui/button";
  import QrCode from "@lucide/svelte/icons/qr-code";

  interface Props {
    url: string;
  }

  let { url }: Props = $props();

  const uid = $props.id();
  let shown = $state(false);
  // Drawn in the browser: no other site sees the address.
  const image = $derived(shown ? QRCode.toDataURL(url, { width: 192, margin: 2 }) : undefined);
</script>

<div>
  <Button
    variant="ghost-muted"
    aria-expanded={shown}
    aria-controls="{uid}-code"
    onclick={() => (shown = !shown)}
  >
    <QrCode aria-hidden="true" />
    {shown ? "Hide the code" : "Open it on another device"}
  </Button>
  <div id="{uid}-code">
    {#if image}
      {#await image then src}
        <img {src} alt="A code with the address of this page" class="mt-3 size-48 rounded-lg" />
      {/await}
      <p class="mt-2 max-w-prose text-sm text-muted-foreground">
        Open the camera on the other device and point it at the code. It opens {url}
      </p>
    {/if}
  </div>
</div>
