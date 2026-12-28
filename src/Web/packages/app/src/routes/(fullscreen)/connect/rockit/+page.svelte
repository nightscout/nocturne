<script lang="ts">
  import { browser } from "$app/env";
  import { Button } from "#lib/components/ui/button/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import Copy from "@lucide/svelte/icons/copy";
  import Check from "@lucide/svelte/icons/check";
  import { createCopyFeedback } from "#lib/hooks/copy-feedback.svelte.js";

  const copy = createCopyFeedback();
  const instanceUrl = browser ? window.location.origin : "";
</script>

<svelte:head>
  <title>Connect Rockit - Nocturne</title>
</svelte:head>

<div class="flex min-h-screen items-center justify-center p-4">
  <Card class="w-full max-w-md">
    <CardHeader>
      <CardTitle>Connect Rockit</CardTitle>
      <CardDescription>Scan the QR code from Rockit, not from your camera app.</CardDescription>
    </CardHeader>
    <CardContent class="space-y-4">
      <p class="text-sm">
        In Rockit, open Uploads and select Add an upload. Select Scan a QR code instead, then scan
        the code again.
      </p>

      <div class="space-y-2">
        <p class="text-sm font-medium">Connect without the QR code</p>
        <p class="text-muted-foreground text-sm">
          In Rockit, enter this URL in Your Nocturne's address. Rockit opens your browser. Sign in
          there and allow Rockit.
        </p>
        <div class="flex items-center gap-2">
          <code class="bg-muted flex-1 rounded px-3 py-2 text-sm break-all">{instanceUrl}</code>
          <Button
            variant="ghost"
            size="icon"
            aria-label="Copy the Nocturne URL"
            onclick={() => copy.copy(instanceUrl)}
          >
            {#if copy.isCopied()}
              <Check class="h-4 w-4" />
            {:else}
              <Copy class="h-4 w-4" />
            {/if}
          </Button>
        </div>
      </div>
    </CardContent>
  </Card>
</div>
