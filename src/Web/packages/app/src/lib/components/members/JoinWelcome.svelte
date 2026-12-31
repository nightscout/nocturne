<script lang="ts">
  import { page } from "$app/state";
  import { afterNavigate, replaceState } from "$app/navigation";
  import { Artwork } from "water-ui";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import X from "@lucide/svelte/icons/x";
  import { getMyTenants } from "#lib/api/generated/myTenants.generated.remote.js";
  import { shownAddress } from "#lib/navigation/shown-address.js";
  import { isWelcomeViewer, takeWelcome } from "./welcome";

  let shown = $state(false);

  // Stripped on sight, so a reload, a bookmark or the back button never greets
  // anyone twice.
  $effect(() => {
    const rest = takeWelcome(shownAddress());
    if (!rest) return;
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- the current page's URL minus one param, already resolved
    replaceState(rest, {});
    shown = isWelcomeViewer(page.data.effectivePermissions ?? []);
  });

  // The layout persists across pages, so the greeting belongs to the page it
  // arrived on. The arrival itself also reports here, carrying the marker;
  // the replaceState that strips it is shallow and reports nothing.
  afterNavigate(({ to }) => {
    if (to?.url && takeWelcome(to.url)) return;
    shown = false;
  });

  // A guest session is a member of no tenant, so it gets the nameless line.
  const tenantsQuery = $derived(shown ? getMyTenants() : undefined);
  const name = $derived(
    tenantsQuery?.current?.find((t) => t.slug === page.data.tenantSlug)?.displayName
  );
</script>

{#if shown}
  <div class="px-3 pt-3 md:px-6 md:pt-6">
    <Card.Root role="status" data-testid="join-welcome" size="sm" class="relative">
      <div class="flex items-center gap-4 pr-8">
        <Artwork
          artwork="connected-shores"
          palette="water"
          motion="auto"
          autoplay="once"
          class="aspect-[3/1] w-36 shrink-0 md:w-56"
        />
        <div class="min-w-0">
          <p class="font-medium">Welcome</p>
          <p class="text-sm text-muted-foreground">
            {#if name}
              You are now viewing {name}'s data.
            {:else}
              You are now viewing the data shared with you.
            {/if}
          </p>
        </div>
      </div>
      <Button
        variant="ghost"
        size="icon-sm"
        class="absolute top-2 right-2"
        aria-label="Dismiss"
        onclick={() => (shown = false)}
      >
        <X />
      </Button>
    </Card.Root>
  </div>
{/if}
