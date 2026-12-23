<script lang="ts">
  import { onMount } from "svelte";
  import { browser } from "$app/env";
  import QRCode from "qrcode";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import DeviceCodeApproval from "#lib/components/oauth/DeviceCodeApproval.svelte";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import WaitForData from "./WaitForData.svelte";
  import {
    appDeepLink,
    connectPageUrl,
    quickConnectText,
    type QuickConnectApp,
  } from "./quick-connect-apps.svelte.js";

  interface Props {
    app: QuickConnectApp;
    /** Origin URL of the Nocturne instance (trailing slash tolerated). */
    instanceUrl: string;
  }

  let { app, instanceUrl }: Props = $props();

  let qrDataUrl = $state<string | null>(null);
  let isAndroid = $state(false);

  let waitForData = $state<ReturnType<typeof WaitForData>>();

  const text = $derived(quickConnectText(app));
  const pageUrl = $derived(connectPageUrl(app, instanceUrl));
  const deepLink = $derived(appDeepLink(app, instanceUrl));

  onMount(async () => {
    if (browser) {
      isAndroid = /android/i.test(navigator.userAgent);
    }
    try {
      qrDataUrl = await QRCode.toDataURL(pageUrl, {
        width: 200,
        margin: 2,
        color: { dark: "#000000", light: "#ffffff" },
      });
    } catch (err) {
      console.warn("[QuickConnect] QR code generation failed:", err);
    }
  });
</script>

{#snippet qrCode(src: string)}
  <div class="flex justify-center">
    <img
      {src}
      alt="QR code to connect {app.name}"
      width="200"
      height="200"
      class="rounded"
    />
  </div>
{/snippet}

<div class="space-y-4">
  <div>
    <p class="text-sm font-medium">Quick connect</p>
    <p class="text-muted-foreground text-sm">{text.intro}</p>
  </div>

  {#if isAndroid}
    <Button href={deepLink} class="w-full">
      <Smartphone class="mr-2 h-4 w-4" />
      Open in {app.name}
    </Button>
    {#if qrDataUrl}
      <details class="text-sm">
        <summary class="text-muted-foreground cursor-pointer">Or scan from another device</summary>
        <div class="pt-3">{@render qrCode(qrDataUrl)}</div>
      </details>
    {/if}
  {:else}
    {#if qrDataUrl}
      {@render qrCode(qrDataUrl)}
      <p class="text-muted-foreground text-center text-sm">
        {#if app.scansWithCamera}
          Scan this QR code with your phone's camera
        {:else}
          In {app.name}, select Settings → Account → Connect with QR and scan this code
        {/if}
      </p>
    {/if}
    {#if app.scansWithCamera}
      <details class="text-sm">
        <summary class="text-muted-foreground cursor-pointer">
          Or open this link on your phone
        </summary>
        <code class="bg-muted mt-2 block rounded px-3 py-2 text-xs break-all">{pageUrl}</code>
      </details>
    {/if}
  {/if}

  <Separator />

  <div class="space-y-3">
    <div>
      <p class="text-sm font-medium">Enter authorization code</p>
      <p class="text-muted-foreground text-sm">{text.code}</p>
    </div>

    <DeviceCodeApproval onApproved={() => waitForData?.restart()} />
  </div>

  {#if app.sourceType}
    <Separator />
    <WaitForData bind:this={waitForData} name={app.name} sourceType={app.sourceType} />
  {/if}
</div>
