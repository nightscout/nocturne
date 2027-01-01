<script lang="ts">
  import { onMount } from "svelte";
  import { replaceState } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { shownAddress } from "#lib/navigation/shown-address.js";
  import { exchangeLoginCode } from "#lib/api/generated/index.js";
  import { redeemRetryMessage } from "#lib/components/auth/redeem-retry.svelte.js";
  import { DeadEndCard } from "#lib/components/shared/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { readHandoffExchange, type HandoffExchange } from "./handoff-link";

  let exchange: HandoffExchange | null = null;
  let missingCode = $state(false);
  let refused = $state(false);
  let retryReason = $state<string | null>(null);

  onMount(() => {
    exchange = readHandoffExchange(shownAddress());
    replaceState(resolve("/(unauthenticated)/auth/handoff"), page.state);
    void signIn();
  });

  async function signIn() {
    retryReason = null;
    if (!exchange) {
      missingCode = true;
      return;
    }

    try {
      const { returnUrl } = await exchangeLoginCode(exchange);
      // A full load rather than a client navigation: the session cookies were set on the exchange
      // response, and this is what makes the server render the destination as the signed-in member.
      window.location.replace(returnUrl ?? "/");
    } catch (err) {
      retryReason = redeemRetryMessage(
        err,
        "Nocturne could not complete the sign-in. Wait a minute and try again."
      );
      refused = retryReason === null;
    }
  }
</script>

<svelte:head>
  <title>Signing you in - Nocturne</title>
  <meta name="robots" content="noindex, nofollow" />
</svelte:head>

<div aria-live="polite">
  {#if missingCode}
    <DeadEndCard icon={AlertTriangle} title="This page has no sign-in code">
      <p>Open your sign-in link again, or sign in the usual way.</p>
      <Button href="/auth/login">Sign in normally</Button>
    </DeadEndCard>
  {:else if refused}
    <DeadEndCard icon={AlertTriangle} title="This sign-in link did not work">
      <p>This sign-in link has expired or was already used.</p>
      <p>You can still sign in the usual way.</p>
      <Button href="/auth/login">Sign in normally</Button>
    </DeadEndCard>
  {:else if retryReason}
    <DeadEndCard icon={AlertTriangle} title="Could not sign you in">
      <p>{retryReason}</p>
      <div class="flex flex-wrap justify-center gap-2">
        <Button onclick={signIn}>Try again</Button>
        <Button variant="outline" href="/auth/login">Sign in normally</Button>
      </div>
    </DeadEndCard>
  {:else}
    <div class="container mx-auto px-4 py-16 flex justify-center">
      <Card.Root class="w-full max-w-md">
        <Card.Header class="items-center text-center">
          <div class="mb-2 flex h-12 w-12 items-center justify-center rounded-full bg-primary/10">
            <Loader2 class="h-6 w-6 text-primary animate-spin" />
          </div>
          <Card.Title>Signing you in</Card.Title>
        </Card.Header>
      </Card.Root>
    </div>
  {/if}
</div>
