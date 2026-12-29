<script lang="ts">
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Check from "@lucide/svelte/icons/check";
  import Copy from "@lucide/svelte/icons/copy";
  import QRCode from "qrcode";
  import { page } from "$app/state";
  import { Button } from "@nocturne/ui/ui/button";
  import { Input } from "@nocturne/ui/ui/input";
  import { copyToClipboard } from "@nocturne/ui/utils";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
  import { copyFragment } from "./plan-copy.js";

  // Without the query, which can have a campaign or a language in it.
  const url = $derived(`${page.url.origin}${page.url.pathname}${copyFragment(guide)}`);
  // Drawn in the browser: no other site sees the plan.
  const image = $derived(
    QRCode.toDataURL(url, { width: 320, margin: 2, errorCorrectionLevel: "L" })
  );

  let copied = $state<"yes" | "failed">();

  async function copy() {
    copied = (await copyToClipboard(url)) ? "yes" : "failed";
  }
</script>

<div class="mx-auto max-w-2xl py-4 lg:py-10">
  <Button variant="ghost-muted" onclick={() => open({ kind: "map" })}>
    <ArrowLeft aria-hidden="true" />
    My plan
  </Button>
  <div class="mt-6">
    <GuideHeading>Continue on another device</GuideHeading>
    <div class="mt-4 max-w-prose space-y-2 text-muted-foreground">
      <p>
        Point the camera of the other device at the code. You can also copy the link and send it to
        yourself.
      </p>
      <p class="text-foreground">
        The link is a copy of your plan as it is now. The two devices do not stay the same after
        that. When you want to change to another device again, make a new link.
      </p>
      <p>
        The other device then asks if you want to use the plan. If it does not ask, the link is not
        complete.
      </p>
    </div>
    {#await image then src}
      <img {src} alt="A code with the link to your plan" class="mt-6 size-64 rounded-lg" />
    {/await}
    <div class="mt-6">
      <Button size="cta" onclick={copy}>
        {#if copied === "yes"}
          <Check aria-hidden="true" />
          Copied
        {:else}
          <Copy aria-hidden="true" />
          Copy the link
        {/if}
      </Button>
      <p class="mt-2 text-sm text-muted-foreground" aria-live="polite">
        {#if copied === "yes"}
          The link is copied. You can paste it now.
        {:else if copied === "failed"}
          The browser did not copy it. Copy the link from this field, or use the code.
        {/if}
      </p>
      {#if copied === "failed"}
        <Input
          readonly
          value={url}
          aria-label="The link to your plan"
          class="mt-2"
          onfocus={(event) => event.currentTarget.select()}
        />
      {/if}
    </div>
    <div
      class="mt-8 max-w-prose space-y-2 border-t border-border pt-6 text-sm text-muted-foreground"
    >
      <p>
        The link has your answers and the steps that you finished. A person who gets it can see
        which devices and apps you selected.
      </p>
      <p>It does not have the name, the address of your site, a password or a key.</p>
    </div>
  </div>
</div>
