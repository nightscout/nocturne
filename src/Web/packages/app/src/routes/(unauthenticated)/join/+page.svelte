<script lang="ts">
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Check from "@lucide/svelte/icons/check";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import UserPlus from "@lucide/svelte/icons/user-plus";
  import RevealArtwork from "#lib/components/shared/RevealArtwork.svelte";
  import { fingerprintArtwork } from "#lib/watercolour-icons.js";
  import {
    startRegistration,
    type PublicKeyCredentialCreationOptionsJSON,
  } from "@simplewebauthn/browser";
  import { page } from "$app/state";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import {
    getInviteInfo,
    acceptInvite,
  } from "#lib/api/generated/memberInvites.generated.remote.js";
  import { inviteOptions, inviteComplete } from "#lib/api/generated/passkeys.generated.remote.js";
  import { getOidcProviders } from "#routes/(unauthenticated)/auth/auth.remote.js";
  import { validateSession } from "#lib/components/auth/sign-in-result.js";
  import { inviteRetryMessage } from "#lib/components/auth/redeem-retry.svelte.js";
  import RetryLinkButton from "#lib/components/auth/RetryLinkButton.svelte";
  import RecoveryCodes from "#lib/components/auth/RecoveryCodes.svelte";
  import OidcProviderButtons from "#lib/components/auth/OidcProviderButtons.svelte";
  import { choiceKey, choiceSignInAddress } from "#lib/components/auth/provider-choice.js";
  import { hardNavigate } from "#lib/navigation/hard-navigate.js";
  import type { OidcProviderInfo } from "@nocturne/api-client";
  import PasskeyRegistrationForm from "#lib/components/auth/PasskeyRegistrationForm.svelte";
  import InviteSummary from "#lib/components/members/InviteSummary.svelte";
  import {
    describePasskeyError,
    parseCeremonyOptions,
  } from "#lib/components/auth/passkey-errors.js";
  import { FormError, describeSubmitError } from "#lib/forms/index.js";
  import { signInFailedError } from "#lib/forms/submit-messages.svelte.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { withWelcome } from "#lib/components/members/welcome.js";

  // ── URL params ────────────────────────────────────────────────────
  const token = $derived(page.url.searchParams.get("token") ?? "");

  // ── Remote data ───────────────────────────────────────────────────
  const inviteInfoQuery = $derived(token ? getInviteInfo(token) : undefined);
  retainQuery(() => inviteInfoQuery);
  const oidcQuery = getOidcProviders();

  const inviteInfo = $derived(inviteInfoQuery?.current);
  const oidc = $derived(oidcQuery.current);
  const hasOidc = $derived(oidc?.enabled && (oidc?.providers?.length ?? 0) > 0);

  // Who is looking at this invite. The session cookie is domain-wide, so someone who follows
  // another patient on this instance arrives here already signed in; the backend reports that
  // against the invite rather than against tenant membership, which they do not yet have.
  const viewer = $derived(inviteInfo?.viewer);
  const isSignedIn = $derived(Boolean(viewer?.subjectId));
  const isAlreadyMember = $derived(viewer?.isMember ?? false);
  const wasRemoved = $derived(viewer?.wasRemovedSince ?? false);

  const inviteRefusals = () => ({
    member_invite_own:
      "You made this invite, so you cannot accept it. Ask another member to invite you.",
    member_invite_maker_may_not_give:
      "The person who made this invite can no longer give this access. To join, you need a new invite.",
    member_invite_removed_since:
      "You were removed from this site after this invite was made. To join, you need a new invite.",
  });

  // ── Invite validity ───────────────────────────────────────────────
  // An invite that can no longer be accepted comes back as an error carrying the reason, not as a
  // record with its validity flags set — the details of a spent invite aren't served to whoever
  // holds the link.
  const retryReason = $derived(inviteRetryMessage(inviteInfoQuery?.error));
  const inviteError = $derived.by(() => {
    if (!token) return "No invite token provided. Check the link you were given.";
    if (retryReason) return retryReason;
    if (inviteInfoQuery?.error)
      return describeSubmitError(
        inviteInfoQuery.error,
        "This invite link is invalid or has expired.",
        inviteRefusals()
      );
    return null;
  });

  // ── Accept invite (authenticated) ────────────────────────────────
  let isAccepting = $state(false);
  let acceptError = $state<string | null>(null);

  async function handleAcceptInvite() {
    isAccepting = true;
    acceptError = null;
    try {
      await acceptInvite(token);
      await goHome(true);
    } catch (err) {
      console.error("Accepting the invite failed:", err);
      acceptError = describeSubmitError(
        err,
        "We could not add you to this instance. Try again in a moment.",
        inviteRefusals()
      );
    } finally {
      isAccepting = false;
    }
  }

  // ── OIDC login ───────────────────────────────────────────────────
  let isRedirecting = $state(false);
  let selectedProvider = $state<string | null>(null);

  function loginWithProvider(provider: OidcProviderInfo) {
    isRedirecting = true;
    selectedProvider = choiceKey(provider);
    hardNavigate(choiceSignInAddress(provider, `/join?token=${encodeURIComponent(token)}`));
  }

  // ── Passkey registration ─────────────────────────────────────────
  let isRegistering = $state(false);
  let registrationComplete = $state(false);
  let recoveryCodes = $state<string[]>([]);
  let passkeyError = $state<string | null>(null);

  async function handlePasskeyRegister(username: string, displayName: string) {
    isRegistering = true;
    passkeyError = null;

    try {
      const response = await inviteOptions({
        token,
        username,
        displayName,
      });
      const options = parseCeremonyOptions<PublicKeyCredentialCreationOptionsJSON>(
        response.options
      );
      const challengeToken = response.challengeToken ?? "";

      const attestation = await startRegistration({ optionsJSON: options });

      const result = await inviteComplete({
        token,
        username,
        attestationResponseJson: JSON.stringify(attestation),
        challengeToken,
      });

      const issuedCodes = result.recoveryCodes ?? [];
      if ((await validateSession(result.accessToken, issuedCodes)) === "refused") {
        passkeyError = signInFailedError();
        return;
      }

      registrationComplete = true;
      recoveryCodes = issuedCodes;
    } catch (err) {
      console.error("Passkey registration from invite failed:", err);
      passkeyError = describePasskeyError(
        err,
        "register",
        "We could not create your account. Try again.",
        inviteRefusals()
      );
    } finally {
      isRegistering = false;
    }
  }

  // The member is already signed in here, so the step cannot hold the join up: it skips itself
  // wherever it does not apply.
  function askForRecoveryEmail() {
    const params = new URLSearchParams({ next: withWelcome(resolve("")) });
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- a fixed same-origin route
    return goto(`/join/recovery-email?${params.toString()}`, { replace: true });
  }

  function goHome(joined = false) {
    const home = resolve("");
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- resolved above; the welcome marker only adds a query
    return goto(joined ? withWelcome(home) : home, { replace: true });
  }
</script>

<svelte:head>
  <title>Join - Nocturne</title>
</svelte:head>

<div class="flex flex-1 items-center justify-center p-4">
  <Card.Root class="w-full max-w-md">
    {#if inviteError}
      <!-- Error state -->
      <Card.Header class="space-y-1 text-center" aria-live="polite">
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-destructive/10"
        >
          <AlertTriangle class="h-6 w-6 text-destructive" />
        </div>
        <Card.Title class="text-2xl font-bold">
          {retryReason ? "Could not open the invite" : "Invite unavailable"}
        </Card.Title>
        <Card.Description>{inviteError}</Card.Description>
      </Card.Header>
      {#if retryReason}
        <Card.Content>
          <RetryLinkButton query={inviteInfoQuery} class="w-full" size="lg" />
        </Card.Content>
      {/if}
    {:else if !inviteInfo}
      <!-- Loading state -->
      <Card.Header class="space-y-1 text-center">
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-primary/10"
        >
          <Loader2 class="h-6 w-6 text-primary animate-spin" />
        </div>
        <Card.Title class="text-2xl font-bold">Loading invite...</Card.Title>
      </Card.Header>
    {:else if registrationComplete}
      <!-- Passkey registration complete — show recovery codes -->
      <Card.Header class="space-y-1 text-center">
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-success/10"
        >
          <Check class="h-6 w-6 text-success" />
        </div>
        <Card.Title class="text-2xl font-bold">You are in</Card.Title>
        <Card.Description>
          {#if inviteInfo.tenantName}
            We created your account and added you to {inviteInfo.tenantName}.
          {:else}
            We created your account and added you to the site.
          {/if}
        </Card.Description>
      </Card.Header>

      <Card.Content>
        <RecoveryCodes
          codes={recoveryCodes}
          onContinue={askForRecoveryEmail}
          continueLabel="Continue to Nocturne"
        />
      </Card.Content>
    {:else if isAlreadyMember}
      <!-- Signed in and already a member of this site -->
      <Card.Header class="space-y-1 text-center">
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-primary/10"
        >
          <Check class="h-6 w-6 text-primary" />
        </div>
        <Card.Title class="text-2xl font-bold">You are already a member</Card.Title>
        <Card.Description>
          {#if inviteInfo.tenantName}
            You already have access to <strong>{inviteInfo.tenantName}</strong>.
          {:else}
            You already have access to this site.
          {/if}
        </Card.Description>
      </Card.Header>

      <Card.Content>
        <Button class="w-full" size="lg" onclick={() => goHome()}>Continue to Nocturne</Button>
      </Card.Content>
    {:else if wasRemoved}
      <Card.Header class="space-y-1 text-center">
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-destructive/10"
        >
          <AlertTriangle class="h-6 w-6 text-destructive" />
        </div>
        <Card.Title class="text-2xl font-bold">You cannot use this invite</Card.Title>
        <Card.Description>
          {inviteRefusals().member_invite_removed_since}
        </Card.Description>
      </Card.Header>
    {:else if isSignedIn}
      <!-- Signed in as someone who is not a member yet — just accept the invite -->
      <Card.Header class="space-y-1 text-center">
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-primary/10"
        >
          <UserPlus class="h-6 w-6 text-primary" />
        </div>
        <Card.Title class="text-2xl font-bold">Accept invite</Card.Title>
        {#if viewer?.name}
          <Card.Description>You are signed in as <strong>{viewer.name}</strong></Card.Description>
        {/if}
      </Card.Header>

      <Card.Content>
        <div class="space-y-4">
          <InviteSummary invite={inviteInfo} signedIn />

          {#if inviteInfo.grantsAccess}
            <FormError issues={acceptError} focusOnShow />

            <Button class="w-full" size="lg" disabled={isAccepting} onclick={handleAcceptInvite}>
              {#if isAccepting}
                <Loader2 class="mr-2 h-5 w-5 animate-spin" />
                Joining...
              {:else}
                <UserPlus class="mr-2 h-5 w-5" />
                Accept invite
              {/if}
            </Button>
          {/if}
        </div>
      </Card.Content>
    {:else}
      <!-- Not authenticated — show OIDC + passkey options -->
      <Card.Header class="space-y-1 text-center">
        <RevealArtwork
          icon={fingerprintArtwork}
          palette="water"
          motion="auto"
          autoplay="once"
          class="mx-auto mb-4 size-56"
        />
        <Card.Title class="text-2xl font-bold">Join Nocturne</Card.Title>
      </Card.Header>

      <Card.Content>
        <div class="space-y-4">
          <InviteSummary invite={inviteInfo} signedIn={false} />

          {#if inviteInfo.grantsAccess}
            <FormError issues={passkeyError} focusOnShow />

            {#if hasOidc && oidc}
              <OidcProviderButtons
                providers={oidc.providers}
                disabled={isRedirecting || isRegistering}
                onLogin={loginWithProvider}
                {isRedirecting}
                {selectedProvider}
              />
            {/if}

            <PasskeyRegistrationForm
              onRegister={handlePasskeyRegister}
              disabled={isRedirecting}
              {isRegistering}
            />
          {/if}
        </div>
      </Card.Content>
    {/if}
  </Card.Root>
</div>
