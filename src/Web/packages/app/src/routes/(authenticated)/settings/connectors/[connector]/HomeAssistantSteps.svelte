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
          <p>
            Home Assistant {HOME_ASSISTANT.marketplaceFrom} or later: open Settings, and then the
            Marketplace. Add this address as a custom repository. It is an integration. Do not
            install HACS on this version. The Marketplace takes its place.
          </p>
          <p>
            Home Assistant {HOME_ASSISTANT.hacsUntil} or older: in HACS, open the menu and select
            "Custom repositories". Paste this address, and select "Integration". If you do not have
            HACS, install it first with the instructions at hacs.xyz.
          </p>
          <p>
            People installed Nocturne through HACS. We could not confirm that the Marketplace
            accepts it, so that way possibly does not work yet.
          </p>
        </div>
        {@render address(HOME_ASSISTANT.repository, "Copy the address of the repository")}
      </li>
      <li class="pl-2">
        <p class="font-medium">Install Nocturne</p>
        <p class="mt-1 text-sm text-muted-foreground">
          Search for Nocturne in the Marketplace or in HACS, and install it. Then restart Home
          Assistant.
        </p>
      </li>
      <li class="pl-2">
        <p class="font-medium">Connect it to this site</p>
        <p class="mt-1 text-sm text-muted-foreground">
          In Home Assistant, go to Settings, then Devices & Services, then Add Integration. Search
          for Nocturne and select it. Enter this address as "Instance URL". For "Glucose units",
          select "Same as Nocturne". Then sign in to Nocturne, and select "Approve".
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
