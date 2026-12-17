<script lang="ts">
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Link2 from "@lucide/svelte/icons/link-2";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import KeyRound from "@lucide/svelte/icons/key-round";
  import RevealArtwork from "#lib/components/shared/RevealArtwork.svelte";
  import { fingerprintArtwork } from "#lib/watercolour-icons.js";
  import { getAuthState, getOidcProviders } from "../auth.remote";
  import { getAuthStatus } from "#lib/api/generated/index.js";
  import { page } from "$app/state";
  import { clearMemberStorage } from "#lib/stores/member-storage.js";
  import { goToReturnUrl } from "#lib/navigation/return-url.js";
  import { safeReturnUrl } from "#lib/navigation/safe-return-url.js";
  import { resolve } from "$app/paths";
  import LoginForm from "#lib/components/auth/LoginForm.svelte";
  import RequestMembershipDialog from "#lib/components/members/RequestMembershipDialog.svelte";
  import GuestCodeForm from "#lib/components/auth/GuestCodeForm.svelte";
  import { dismissGuestCode, restoreGuestCode } from "#lib/components/auth/guest-code-dismissal.js";

  let { data } = $props();

  // Check auth state and redirect if already logged in
  const authStateQuery = getAuthState();

  // Check if tenant allows access requests
  const authStatusQuery = getAuthStatus();
  const allowAccessRequests = $derived(authStatusQuery.current?.allowAccessRequests ?? false);
  const emailRecoveryOffered = $derived(authStatusQuery.current?.emailRecoveryOffered ?? false);

  let showRequestDialog = $state(false);

  let guestCodeChoice = $state<"dismissed" | "restored" | null>(null);
  const guestCodePending = $derived(data.guestCodePending === true);
  const guestCodeDismissed = $derived(
    guestCodeChoice ? guestCodeChoice === "dismissed" : data.guestCodeDismissed === true
  );
  const showGuestCode = $derived(guestCodePending && !guestCodeDismissed);

  const returnUrl = $derived(safeReturnUrl(page.url.searchParams.get("returnUrl")));

  // Resolved once by the root layout; here it decides which sign-in methods can work at all.
  const tenantless = $derived(page.data.tenantless === true);

  // The API sends a refused provider sign-in back here with the reason it was refused.
  const notAMember = $derived(page.url.searchParams.get("reason") === "not_a_member");

  // The API sends a provider sign-in here when the address the provider verified is an account's.
  // The identity is added once that account signs in the usual way.
  const accountMatch = $derived(page.url.searchParams.get("reason") === "account_match");
  const providersQuery = getOidcProviders();
  const matchedProviderName = $derived(
    providersQuery.current?.providers.find((p) => p.id === page.url.searchParams.get("provider"))
      ?.name
  );

  // Redirect if already authenticated. A session that ended while the browser was closed lands
  // here, so once the server says nobody is signed in, what the browser kept for a member goes.
  $effect(() => {
    const currentAuth = authStateQuery.current;
    if (currentAuth?.isAuthenticated && currentAuth?.user) {
      void goToReturnUrl(returnUrl, { replace: true });
    } else if (currentAuth && !currentAuth.isAuthenticated && !currentAuth.unreadable) {
      clearMemberStorage();
    }
  });
</script>

<svelte:head>
  <title>Sign in - Nocturne</title>
</svelte:head>

<div class="flex flex-1 items-center justify-center p-4">
  <Card.Root class="w-full max-w-md" data-testid="sign-in-card">
    <Card.Header class="space-y-1 text-center">
      {#if showGuestCode}
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-primary/10"
        >
          <KeyRound class="h-6 w-6 text-primary" />
        </div>
      {/if}
      {#if showGuestCode}
        <Card.Title class="text-2xl font-bold">Enter your guest code</Card.Title>
        <Card.Description>
          Enter the code you were given to view health data. The code works once. This device stays
          signed in for 48 hours.
        </Card.Description>
      {:else}
        <Card.Title class="text-2xl font-bold">Welcome to Nocturne</Card.Title>
        <Card.Description>Sign in to access your glucose data and settings</Card.Description>
      {/if}
    </Card.Header>

    {#if notAMember}
      <div class="px-6 pb-4" data-testid="sign-in-refused">
        <Alert.Root variant="destructive">
          <AlertTriangle class="h-4 w-4" />
          <Alert.Description>
            {#if tenantless}
              Nocturne has no account for that sign-in. To get an account, use an invite link.
            {:else}
              You are not a member of this site. Ask the site owner for access.
            {/if}
          </Alert.Description>
        </Alert.Root>
      </div>
    {/if}

    {#if accountMatch}
      <div class="px-6 pb-4" data-testid="sign-in-account-match">
        <Alert.Root>
          <Link2 class="h-4 w-4" />
          <Alert.Title>You already have an account</Alert.Title>
          <Alert.Description>
            {#if matchedProviderName}
              Sign in one time with your usual method. Then you can also sign in with {matchedProviderName}.
            {:else}
              Sign in one time with your usual method. Then you can also sign in with this provider.
            {/if}
          </Alert.Description>
        </Alert.Root>
      </div>
    {/if}

    {#if showGuestCode}
      <Card.Content data-testid="login-guest-code"><GuestCodeForm {returnUrl} /></Card.Content>

      <Card.Footer class="flex flex-col space-y-2">
        <Button
          variant="link"
          data-testid="dismiss-guest-code"
          onclick={() => {
            dismissGuestCode();
            guestCodeChoice = "dismissed";
          }}
        >
          <ArrowLeft class="mr-1 h-4 w-4" />
          Not signing in with a one-time guest code
        </Button>
      </Card.Footer>
    {:else}
      <Card.Content>
        <div class="mb-4 flex justify-center">
          <RevealArtwork
            icon={fingerprintArtwork}
            palette="water"
            motion="auto"
            autoplay="once"
            class="size-56"
          />
        </div>

        <LoginForm {returnUrl} {tenantless} pendingStepUpToken={data.stepUpToken} />
      </Card.Content>

      <Card.Footer class="flex flex-col space-y-2">
        {#if guestCodePending}
          <div class="text-center">
            <Button
              variant="link"
              data-testid="restore-guest-code"
              onclick={() => {
                restoreGuestCode();
                guestCodeChoice = "restored";
              }}
            >
              <KeyRound class="mr-1 h-4 w-4" />
              Have a one-time guest code?
            </Button>
          </div>
        {/if}
        {#if allowAccessRequests}
          <div class="text-center">
            <Button
              variant="link"
              data-testid="request-membership-link"
              onclick={() => (showRequestDialog = true)}>Request membership</Button
            >
          </div>
        {/if}
        <div class="text-center text-xs text-muted-foreground">
          <p>
            By signing in, you agree to our

            <a href={resolve("terms")} class="underline hover:text-foreground">terms of service</a>

            and

            <a href={resolve("privacy")} class="underline hover:text-foreground">privacy policy</a>
          </p>
        </div>
        {#if !authStatusQuery.loading}
          <div class="text-center text-xs text-muted-foreground">
            <p>
              {#if emailRecoveryOffered}
                <a
                  href={resolve("auth/recovery/email")}
                  class="underline hover:text-foreground"
                  data-testid="cant-sign-in-link">Cannot sign in?</a
                >
              {:else}
                Having trouble signing in?

                <a href={resolve("auth/help")} class="underline hover:text-foreground">Get help</a>
              {/if}
            </p>
          </div>
        {/if}
      </Card.Footer>
    {/if}
  </Card.Root>
</div>

<RequestMembershipDialog bind:open={showRequestDialog} />
