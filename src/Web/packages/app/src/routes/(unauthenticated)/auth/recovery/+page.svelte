<script lang="ts">
  import { onMount } from "svelte";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { FormError, FormField } from "#lib/forms/index.js";
  import { redeemRetryMessage } from "#lib/components/auth/redeem-retry.svelte.js";
  import ShieldAlert from "@lucide/svelte/icons/shield-alert";
  import KeyRound from "@lucide/svelte/icons/key-round";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import {
    getAuthStatus,
    recoveryModeRedeem,
  } from "#lib/api/generated/passkeys.generated.remote.js";
  import { goto, replaceState } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { recoveryEnrolmentAddress } from "#lib/navigation/recovery-enrolment.js";
  import { page } from "$app/state";
  import { shownAddress } from "#lib/navigation/shown-address.js";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import RecoveryNextStep from "#lib/components/auth/RecoveryNextStep.svelte";
  import LockedOutMembers from "#lib/components/members/LockedOutMembers.svelte";

  // A link an administrator or an email sends carries the code, so the member lands here and goes
  // straight on to adding a sign-in method.
  const linkedCode = shownAddress().searchParams.get("code");

  const authStatusQuery = getAuthStatus();
  const emailRecoveryOffered = $derived(authStatusQuery.current?.emailRecoveryOffered ?? false);

  let code = $state(linkedCode ?? "");
  let isRedeeming = $state(false);
  let errorMessage = $state<string | null>(null);
  let codeRefused = $state(false);

  /**
   * Spends the recovery code. It names the account itself, so nobody types a username here: the
   * page that follows enrols onto whichever account the code was issued for.
   */
  async function redeem() {
    if (isRedeeming || !code.trim()) return;
    isRedeeming = true;
    errorMessage = null;
    codeRefused = false;

    try {
      const { username } = await recoveryModeRedeem({ code: code.trim() });

      // eslint-disable-next-line svelte/no-navigation-without-resolve -- a resolved route plus its query
      await goto(recoveryEnrolmentAddress(username ?? ""), { replace: true });
    } catch (err) {
      const retryReason = redeemRetryMessage(
        err,
        "Nocturne could not check the recovery code or link. Wait a minute and try again."
      );
      codeRefused = retryReason === null;
      errorMessage = retryReason ?? "That recovery code or link has expired or was already used.";
    } finally {
      isRedeeming = false;
    }
  }

  function handleSubmit(event: SubmitEvent) {
    event.preventDefault();
    void redeem();
  }

  onMount(() => {
    if (!linkedCode) return;
    // The code is single-use, but it still should not linger in the address bar or history.
    replaceState(resolve("/(unauthenticated)/auth/recovery"), page.state);
    void redeem();
  });
</script>

<svelte:head>
  <title>Recover your account - Nocturne</title>
  <meta name="robots" content="noindex, nofollow" />
</svelte:head>

<div class="flex min-h-screen flex-col items-center justify-center gap-4 p-4">
  <Card.Root class="w-full max-w-md">
    <Card.Header class="text-center">
      <div
        class="mx-auto mb-2 flex h-12 w-12 items-center justify-center rounded-full bg-warning/10"
      >
        <ShieldAlert class="h-6 w-6 text-warning" />
      </div>
      <Card.Title class="text-xl">Recover your account</Card.Title>
      <Card.Description>
        Use a recovery code from an administrator, or open the link sent to your email. It lets you
        add one new way to sign in.
      </Card.Description>
    </Card.Header>

    <Card.Content class="space-y-4">
      <form class="space-y-4" onsubmit={handleSubmit}>
        <FormField label="Recovery code from your administrator" id="recovery-mode-code" required>
          {#snippet control(field)}
            <Input
              {...field}
              name="code"
              type="text"
              autocomplete="one-time-code"
              autocapitalize="none"
              spellcheck={false}
              bind:value={code}
              disabled={isRedeeming}
            />
          {/snippet}
        </FormField>

        <FormError issues={errorMessage} focusOnShow />

        {#if codeRefused}
          <RecoveryNextStep {emailRecoveryOffered} />
        {/if}

        <Button type="submit" class="w-full" size="lg" disabled={!code.trim() || isRedeeming}>
          {#if isRedeeming}
            <Loader2 class="mr-2 h-5 w-5 animate-spin" />
            Checking code...
          {:else}
            <KeyRound class="mr-2 h-5 w-5" />
            Continue
          {/if}
        </Button>
      </form>
    </Card.Content>

    <Card.Footer class="justify-center">
      <a href={resolve("auth/login")} class="text-xs text-muted-foreground hover:underline">
        Sign in with your own recovery code instead
      </a>
    </Card.Footer>
  </Card.Root>

  {#if page.data.isAuthenticated}
    <LockedOutMembers signInRequired={isHandedOffSession()} />
  {/if}
</div>
