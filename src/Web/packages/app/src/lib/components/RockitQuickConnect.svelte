<script lang="ts">
  import { onMount } from "svelte";
  import QRCode from "qrcode";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import DeviceCodeApproval from "#lib/components/oauth/DeviceCodeApproval.svelte";
  import { buildRockitConnectPageUrl } from "#lib/utils/rockit-links.js";

  interface Props {
    /** Origin URL of the Nocturne instance (trailing slash tolerated). */
    instanceUrl: string;
  }

  let { instanceUrl }: Props = $props();

  let qrDataUrl = $state<string | null>(null);

  onMount(async () => {
    try {
      qrDataUrl = await QRCode.toDataURL(buildRockitConnectPageUrl(instanceUrl), {
        width: 200,
        margin: 2,
        color: { dark: "#000000", light: "#ffffff" },
      });
    } catch (err) {
      console.warn("[RockitQuickConnect] QR code generation failed:", err);
    }
  });
</script>

<div class="space-y-4">
  <div>
    <p class="text-sm font-medium">Quick connect</p>
    <p class="text-muted-foreground text-sm">
      In Rockit, open Uploads and select Add an upload. Select Scan a QR code instead, then scan
      this code.
    </p>
  </div>

  {#if qrDataUrl}
    <div class="flex justify-center">
      <img
        src={qrDataUrl}
        alt="QR code to connect Rockit"
        width="200"
        height="200"
        class="rounded"
      />
    </div>
  {/if}

  <Separator />

  <div class="space-y-3">
    <div>
      <p class="text-sm font-medium">Enter authorization code</p>
      <p class="text-muted-foreground text-sm">
        Rockit shows a short code after the scan. Enter it here to approve the connection.
      </p>
    </div>

    <DeviceCodeApproval />
  </div>

  <Separator />

  <p class="text-muted-foreground text-sm">
    If you use Nocturne on the same phone as Rockit, enter the Nocturne URL below in Rockit. Rockit
    opens your browser. Sign in there and allow Rockit.
  </p>
</div>
