<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import Copy from "@lucide/svelte/icons/copy";
  import { page } from "$app/state";
  import { Button } from "#lib/components/ui/button/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { HOME_ASSISTANT } from "#lib/constants/home-assistant.js";
  import { copyToClipboard } from "#lib/utils/index.js";

  let copied = $state<string>();
  let failed = $state(false);

  async function copy(text: string) {
    failed = !(await copyToClipboard(text));
    copied = failed ? undefined : text;
  }
</script>

{#snippet address(text: string, name: string)}
  <div class="mt-2 flex flex-wrap items-center gap-2">
    <code class="min-w-0 rounded-md bg-muted px-3 py-2 text-sm wrap-anywhere">{text}</code>
    <Button
      variant="outline"
      size="sm"
      aria-label={copied === text ? "Copied" : name}
      onclick={() => copy(text)}
    >
      {#if copied === text}
        <Check aria-hidden="true" />
        Copied
      {:else}
        <Copy aria-hidden="true" />
        Copy
      {/if}
    </Button>
  </div>
{/snippet}

<Card>
  <CardHeader>
    <CardTitle>Set up Home Assistant</CardTitle>
    <CardDescription>
      You do these steps in Home Assistant, with the Nocturne integration.
    </CardDescription>
  </CardHeader>
  <CardContent>
    <ol class="list-decimal space-y-6 pl-5 marker:font-medium">
      <li class="pl-2">
        <p class="font-medium">Add the Nocturne repository</p>
        <div class="mt-1 space-y-2 text-sm text-muted-foreground">
          <p>To see the version, open Settings, and then About, in Home Assistant.</p>
          <p>
            Home Assistant {HOME_ASSISTANT.marketplaceFrom} or later: this needs a GitHub account. A
            free one is sufficient. As an administrator, open Settings, and then Marketplace. The
            first time, read the warning and accept it. In the upper-right corner, select "{
              HOME_ASSISTANT.marketplace.add
            }". Paste this address in "{HOME_ASSISTANT.marketplace.field}", and select "Add".
          </p>
          <p>
            Home Assistant {HOME_ASSISTANT.hacsUntil} or older: in HACS, select the three dots in
            the top right corner, and then "{HOME_ASSISTANT.hacs.add}". Paste this address, select
            the type "Integration", and select "ADD". If you do not have HACS, install it first with
            the instructions at hacs.xyz.
          </p>
        </div>
        {@render address(HOME_ASSISTANT.repository, "Copy the address of the repository")}
      </li>
      <li class="pl-2">
        <p class="font-medium">Install Nocturne</p>
        <div class="mt-1 space-y-2 text-sm text-muted-foreground">
          <p>
            In the Marketplace, open the page of Nocturne. Select "{
              HOME_ASSISTANT.marketplace.install
            }", and then "{HOME_ASSISTANT.marketplace.install}" again in the box that opens. The
            setup of Nocturne opens by itself. If a restart is necessary, a repair in Settings,
            System, Repairs says so.
          </p>
          <p>In HACS, find Nocturne and download it. Then restart Home Assistant.</p>
        </div>
      </li>
      <li class="pl-2">
        <p class="font-medium">Connect it to this site</p>
        <p class="mt-1 text-sm text-muted-foreground">
          If the setup of Nocturne is not open, go to Settings, then Devices & services, and add an
          integration. Search for Nocturne and select it. Enter this address as "Instance URL". For
          "Glucose units", select "Same as Nocturne". Then sign in to Nocturne, and select
          "Approve".
        </p>
        {@render address(page.url.origin, "Copy the address of this site")}
      </li>
      <li class="pl-2">
        <p class="font-medium">Look at the glucose</p>
        <p class="mt-1 text-sm text-muted-foreground">
          "Current Glucose" shows the same number and unit as Nocturne. "Active Basal Rate" and
          "Pump Reservoir" can be unavailable, also when the other values work.
        </p>
      </li>
    </ol>
    <p class="mt-4 text-sm text-destructive" role="status">
      {#if failed}
        The browser did not copy it. Select the address and copy it yourself.
      {:else if copied}
        <span class="sr-only">The address is copied.</span>
      {/if}
    </p>
  </CardContent>
</Card>
