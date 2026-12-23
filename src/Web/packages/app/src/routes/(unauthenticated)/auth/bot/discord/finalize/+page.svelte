<script lang="ts">
  import { page } from "$app/state";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { signInAddress } from "#lib/navigation/sign-in-address.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { Button } from "#lib/components/ui/button/index.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { redeemRetryMessage } from "#lib/components/auth/redeem-retry.svelte.js";
  import RetryLinkButton from "#lib/components/auth/RetryLinkButton.svelte";
  import {
    confirmDiscordLink,
    confirmRelayDiscordLink,
    getDiscordLinkClaim,
    getRelayDiscordClaim,
  } from "./finalize.remote";

  const claim = $derived(page.url.searchParams.get("claim") ?? "");
  /** Present when Nocturne Relay returned the member here, with the state this server signed. */
  const relayState = $derived(page.url.searchParams.get("state") ?? "");
  /** What Nocturne Relay reports when the Discord sign-in did not finish. */
  const relayError = $derived(relayState ? page.url.searchParams.get("error") : null);
  const handedOff = $derived(isHandedOffSession());

  $effect(() => {
    if (!page.data.isAuthenticated && claim) {
      const state = relayState ? `&state=${encodeURIComponent(relayState)}` : "";
      const returnUrl = `/auth/bot/discord/finalize?claim=${encodeURIComponent(claim)}${state}`;
      // eslint-disable-next-line svelte/no-navigation-without-resolve -- the sign-in address is a same-origin path
      goto(signInAddress(returnUrl), { replace: true });
    }
  });

  const claimQuery = $derived(
    page.data.isAuthenticated && claim && !relayState ? getDiscordLinkClaim(claim) : null
  );
  retainQuery(() => claimQuery);
  // The API reads a relayed claim only for the person's own sign-in, so a handed-off session is
  // asked to sign in before it is read.
  const relayQuery = $derived(
    page.data.isAuthenticated && claim && relayState && !handedOff
      ? getRelayDiscordClaim({ claim, state: relayState })
      : null
  );
  retainQuery(() => relayQuery);
  const relayed = $derived(relayQuery?.current);
  const installedGuild = $derived(relayed?.purpose === "install" ? relayed : null);
  const pending = $derived.by(() => {
    if (!relayState) return claimQuery?.current;
    if (relayed?.purpose === "link") return { discordUsername: relayed.discordUsername };
    return relayed === null ? null : undefined;
  });
  const readQuery = $derived(claimQuery ?? relayQuery);
  const retryReason = $derived(
    readQuery?.error
      ? redeemRetryMessage(
          readQuery.error,
          "Nocturne could not check the link. Wait a minute and try again."
        )
      : null
  );

  let linked = $state<{ label: string; displayName: string } | null>(null);
  let isConfirming = $state(false);
  let confirmError = $state<string | null>(null);

  async function handleConfirm() {
    isConfirming = true;
    confirmError = null;
    try {
      linked = relayState
        ? await confirmRelayDiscordLink({ claim, state: relayState })
        : await confirmDiscordLink(claim);
    } catch (err: unknown) {
      const status = errorStatus(err);
      confirmError =
        status === 409
          ? "This Discord account is already linked to another member."
          : status === 400
            ? "This link is expired or invalid. Try again from Settings."
            : describeSubmitError(
                err,
                "We could not complete the Discord link. If the link expired, try again from Settings."
              );
    } finally {
      isConfirming = false;
    }
  }
</script>

<div class="flex flex-col items-center justify-center min-h-screen gap-4 p-6 text-center">
  {#if relayError}
    <h1 class="text-2xl font-bold">Discord did not finish</h1>
    <p class="text-destructive max-w-md">
      {#if relayError === "access_denied"}
        You did not give access in Discord. Start again from settings to try again.
      {:else}
        Discord did not complete the request. Start again from settings to try again.
      {/if}
    </p>
    <a
      href={resolve("settings/integrations/chat")}
      class="px-6 py-2 bg-primary text-primary-foreground rounded-md hover:bg-primary/90"
    >
      Back to settings
    </a>
  {:else if !claim}
    <h1 class="text-2xl font-bold">Missing link details</h1>
    <p class="text-destructive max-w-md">Start linking your Discord account again from settings.</p>
  {:else if linked}
    <h1 class="text-2xl font-bold">Discord account linked</h1>
    <!-- prettier-ignore -->
    <p class="text-muted-foreground max-w-md">
      Your Discord account is now linked as <strong>{linked.displayName}</strong>
      (label <code>{linked.label}</code>). Run <code>/bg</code> in Discord to get started.
    </p>
    <a
      href={resolve("settings/integrations/chat")}
      class="px-6 py-2 bg-primary text-primary-foreground rounded-md hover:bg-primary/90"
    >
      Back to settings
    </a>
  {:else if relayState && handedOff}
    <h1 class="text-2xl font-bold">Link Discord account</h1>
    <SignInGate reason="Sign in again to link your Discord account." />
  {:else if installedGuild}
    <h1 class="text-2xl font-bold">Bot added to your Discord server</h1>
    <p class="text-muted-foreground max-w-md">
      Nocturne Relay added the Nocturne bot to your Discord server. Run <code>/bg</code> there to
      get started.
    </p>
    <a
      href={resolve("settings/integrations/chat")}
      class="px-6 py-2 bg-primary text-primary-foreground rounded-md hover:bg-primary/90"
    >
      Back to settings
    </a>
  {:else if retryReason}
    <h1 class="text-2xl font-bold">Could not open the link</h1>
    <p class="text-destructive max-w-md">{retryReason}</p>
    <RetryLinkButton query={readQuery} />
  {:else if pending === null || readQuery?.error}
    <h1 class="text-2xl font-bold">Cannot complete this link</h1>
    <p class="text-destructive max-w-md">
      This link has expired, or was started from another browser or account. Start linking your
      Discord account again from Settings.
    </p>
    <a
      href={resolve("settings/integrations/chat")}
      class="px-6 py-2 bg-primary text-primary-foreground rounded-md hover:bg-primary/90"
    >
      Back to settings
    </a>
  {:else if pending}
    <h1 class="text-2xl font-bold">Link Discord account</h1>
    <p class="text-muted-foreground max-w-md">
      {#if pending.discordUsername}
        Link the Discord account <strong>@{pending.discordUsername}</strong>
        to your Nocturne account?
      {:else}
        Link the Discord account you just signed in with to your Nocturne account?
      {/if}
      It will be able to read your glucose and acknowledge your alerts.
    </p>
    {#if confirmError}
      <p class="text-destructive max-w-md">{confirmError}</p>
    {/if}
    {#if handedOff}
      <SignInGate reason="Sign in again to link your Discord account." />
    {:else}
      <Button onclick={handleConfirm} disabled={isConfirming}>
        {#if isConfirming}
          <Loader2 class="inline h-4 w-4 animate-spin mr-1" />
        {/if}
        Link account
      </Button>
    {/if}
  {:else}
    <Loader2 class="h-8 w-8 animate-spin text-muted-foreground" />
  {/if}
</div>
