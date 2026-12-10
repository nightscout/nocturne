<script lang="ts">
  import SuccessBanner from "#lib/forms/SuccessBanner.svelte";
  import type { IconArtworkSource } from "water-ui";
  import { fingerprintArtwork } from "#lib/watercolour-icons.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import User from "@lucide/svelte/icons/user";
  import ShieldAlert from "@lucide/svelte/icons/shield-alert";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Info from "@lucide/svelte/icons/info";
  import Server from "@lucide/svelte/icons/server";
  import Fingerprint from "@lucide/svelte/icons/fingerprint-pattern";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import X from "@lucide/svelte/icons/x";
  import QRCode from "qrcode";
  import type { PageData } from "./$types";
  import {
    startRegistration,
    type PublicKeyCredentialCreationOptionsJSON,
  } from "@simplewebauthn/browser";
  import {
    registerOptions,
    registerComplete,
    listCredentials,
    removeCredential,
    getRecoveryStatus,
    regenerateRecoveryCodes,
  } from "#lib/api/generated/passkeys.generated.remote.js";
  import {
    setup as totpSetup,
    verifySetup as totpVerifySetup,
    listCredentials as totpListCredentials,
    removeCredential as totpRemoveCredential,
  } from "#lib/api/generated/totps.generated.remote.js";
  import LinkedOidcIdentities from "#lib/components/settings/LinkedOidcIdentities.svelte";
  import ActiveSessions from "#lib/components/settings/ActiveSessions.svelte";
  import TrustedDevices from "#lib/components/settings/TrustedDevices.svelte";
  import RecoveryEmailSection from "#lib/components/settings/RecoveryEmailSection.svelte";
  import UserProfileCard from "#lib/components/account/UserProfileCard.svelte";
  import SecurityCredentialCard from "#lib/components/account/SecurityCredentialCard.svelte";
  import TotpSetupDialog from "#lib/components/account/TotpSetupDialog.svelte";
  import RecoveryCodes from "#lib/components/auth/RecoveryCodes.svelte";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import {
    describePasskeyError,
    parseCeremonyOptions,
  } from "#lib/components/auth/passkey-errors.js";
  import { describeSubmitError, errorStatus, isSignInRequired } from "#lib/forms/submit-error.js";
  import {
    describeTotpSetupError,
    describeTotpSetupStartError,
  } from "#lib/components/account/totp-errors.js";
  import {
    readRecoveredMethod,
    withoutRecoveredMethod,
  } from "#lib/components/auth/recovered-method.js";
  import { page } from "$app/state";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import { invalidateAll, replaceState } from "$app/navigation";
  import { onMount } from "svelte";

  const { data }: { data: PageData } = $props();

  const user = $derived(data.user);
  const handedOff = $derived(isHandedOffSession());

  // ============================================================================
  // Security State
  // ============================================================================

  const credentialsQuery = listCredentials();
  const recoveryQuery = getRecoveryStatus();

  let errorMessage = $state<string | null>(null);
  let successMessage = $state<{ text: string; wash: boolean; icon?: IconArtworkSource } | null>(null);

  // Passkey add flow
  let isRegistering = $state(false);
  let isSavingPasskey = $state(false);
  let showLabelDialog = $state(false);
  let newPasskeyLabel = $state("");
  // Attestation captured from the WebAuthn ceremony, held until the user names the
  // passkey so register/complete can persist the label alongside the credential.
  let pendingPasskey = $state<{ attestationResponseJson: string; challengeToken: string } | null>(null);

  // Passkey remove flow
  let isRemoving = $state<string | null>(null);
  let showRemoveDialog = $state(false);
  let removeTarget = $state<{ id?: string; label?: string | null } | null>(null);

  // Recovery codes
  let showRegenerateDialog = $state(false);
  let isRegenerating = $state(false);
  let showNewCodesDialog = $state(false);
  let newRecoveryCodes = $state<string[]>([]);

  // ============================================================================
  // TOTP Authenticator State
  // ============================================================================

  const totpQuery = totpListCredentials();
  let showTotpSetup = $state(false);
  let totpSetupData = $state<{ provisioningUri?: string; base32Secret?: string; challengeToken?: string } | null>(null);
  let totpQrDataUrl = $state<string | null>(null);
  let totpVerifyCode = $state("");
  let totpLabel = $state("");
  let totpSetupLoading = $state(false);
  let totpSetupError = $state<string | null>(null);
  let totpRemovingId = $state<string | null>(null);
  let showTotpRemoveDialog = $state(false);
  let totpRemoveTarget = $state<{ id?: string; label?: string | null } | null>(null);

  const totpCredentials = $derived(totpQuery.current ?? []);
  const maxTotpCredentials = 10;

  const credentials = $derived(credentialsQuery.current?.credentials ?? []);
  const primaryAuthFactorCount = $derived(
    credentialsQuery.current?.primaryAuthFactorCount ?? 0
  );
  const recoveryStatus = $derived(recoveryQuery.current);
  const remainingRecoveryCodes = $derived(recoveryStatus?.remainingCodes ?? 0);
  const isSecurityLoading = $derived(credentialsQuery.loading);
  const canRemovePasskey = $derived(primaryAuthFactorCount > 1);

  // A recovery lands here with the method it added in the address; the address is cleaned once read.
  let recovered = $state(readRecoveredMethod(page.url));
  const passkeyMarked = $derived(
    recovered?.passkeyId !== undefined && credentials.some((c) => c.id === recovered?.passkeyId)
  );
  onMount(() => {
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- the current path with the recovery parameters removed
    if (recovered) replaceState(withoutRecoveredMethod(page.url), page.state);
  });

  // Handle ?linked= query param from OIDC link flow return
  $effect(() => {
    const linked = page.url.searchParams.get("linked");
    if (linked === "success") {
      successMessage = { text: "Account linked successfully.", wash: true };
      clearMessages();
    } else if (linked === "already") {
      successMessage = { text: "This account was already linked.", wash: false };
      clearMessages();
    }
    if (linked && typeof window !== "undefined") {
      const url = new URL(window.location.href);
      url.searchParams.delete("linked");
      history.replaceState({}, "", url.toString());
    }
  });
  const maxPasskeys = 20;

  // ============================================================================
  // Passkey registration
  // ============================================================================

  async function handleAddPasskey() {
    if (!user?.name) return;
    isRegistering = true;
    errorMessage = null;

    try {
      // The account the passkey is added to comes from the session, not this call.
      const response = await registerOptions({ username: user.name });
      const options =
        parseCeremonyOptions<PublicKeyCredentialCreationOptionsJSON>(
          response.options
        );
      const challengeToken = response.challengeToken ?? "";

      const attestation = await startRegistration({ optionsJSON: options });

      // Defer completion until the user names the passkey, so the label is persisted
      // with the credential (register/complete accepts it). Completing here would save
      // the credential before the label was ever entered.
      pendingPasskey = {
        attestationResponseJson: JSON.stringify(attestation),
        challengeToken,
      };
      newPasskeyLabel = "";
      showLabelDialog = true;
    } catch (err) {
      console.error("Passkey registration failed:", err);
      errorMessage = describePasskeyError(err, "register", "Failed to register passkey.");
    } finally {
      isRegistering = false;
    }
  }

  /**
   * Finish registration, persisting the entered label (or none, when skipped). The challenge is
   * spent by the first attempt, so a failed attempt closes the dialog and a retry starts again
   * from "Add passkey".
   */
  async function completePasskeyRegistration() {
    if (!pendingPasskey || isSavingPasskey) return;
    isSavingPasskey = true;
    errorMessage = null;

    try {
      await registerComplete({
        attestationResponseJson: pendingPasskey.attestationResponseJson,
        challengeToken: pendingPasskey.challengeToken,
        label: newPasskeyLabel.trim() || undefined,
      }).updates(credentialsQuery);
      successMessage = { text: "Passkey added successfully.", wash: true, icon: fingerprintArtwork };
      clearMessages();
      void invalidateAll();
    } catch (err) {
      const notAdded = "Nocturne did not add the passkey. To try again, select Add passkey.";
      const status = errorStatus(err);
      const answersItself = status === 401 || status === 429 || isSignInRequired(err);
      const refused = status !== undefined && status >= 400 && status < 500;
      errorMessage = refused && !answersItself ? notAdded : describeSubmitError(err, notAdded);
    } finally {
      showLabelDialog = false;
      pendingPasskey = null;
      newPasskeyLabel = "";
      isSavingPasskey = false;
    }
  }

  function skipPasskeyLabel() {
    newPasskeyLabel = "";
    completePasskeyRegistration();
  }

  // ============================================================================
  // Passkey removal
  // ============================================================================

  function confirmRemovePasskey(credential: { id?: string; label?: string | null }) {
    removeTarget = credential;
    showRemoveDialog = true;
  }

  async function handleRemovePasskey() {
    if (!removeTarget?.id) return;
    isRemoving = removeTarget.id;
    errorMessage = null;
    showRemoveDialog = false;

    try {
      await removeCredential(removeTarget.id);
      successMessage = { text: "Passkey removed.", wash: false };
      clearMessages();
      void invalidateAll();
    } catch (err) {
      errorMessage = describeSubmitError(err, "Failed to remove passkey.");
    } finally {
      isRemoving = null;
      removeTarget = null;
    }
  }

  // ============================================================================
  // Recovery codes
  // ============================================================================

  async function handleRegenerateCodes() {
    isRegenerating = true;
    errorMessage = null;
    showRegenerateDialog = false;

    try {
      const result = await regenerateRecoveryCodes();
      newRecoveryCodes = result.codes ?? [];
      showNewCodesDialog = true;
      void invalidateAll();
    } catch (err) {
      errorMessage = describeSubmitError(
        err,
        "Failed to regenerate recovery codes."
      );
    } finally {
      isRegenerating = false;
    }
  }

  // ============================================================================
  // TOTP Authenticator Management
  // ============================================================================

  async function handleStartTotpSetup() {
    totpSetupLoading = true;
    totpSetupError = null;
    totpVerifyCode = "";
    totpLabel = "";
    totpQrDataUrl = null;

    try {
      const result = await totpSetup();
      totpSetupData = {
        provisioningUri: result.provisioningUri,
        base32Secret: result.base32Secret,
        challengeToken: result.challengeToken,
      };

      if (result.provisioningUri) {
        totpQrDataUrl = await QRCode.toDataURL(result.provisioningUri, {
          width: 200,
          margin: 2,
          color: { dark: "#000000", light: "#ffffff" },
        });
      }

      showTotpSetup = true;
    } catch (err) {
      errorMessage = describeTotpSetupStartError(err);
    } finally {
      totpSetupLoading = false;
    }
  }

  async function handleCompleteTotpSetup() {
    if (totpSetupLoading) return;
    if (!totpSetupData?.challengeToken || totpVerifyCode.length !== 6) return;
    totpSetupLoading = true;
    totpSetupError = null;

    try {
      await totpVerifySetup({
        challengeToken: totpSetupData.challengeToken,
        code: totpVerifyCode,
        label: totpLabel.trim() || undefined,
      });

      showTotpSetup = false;
      totpSetupData = null;
      totpQrDataUrl = null;
      totpVerifyCode = "";
      totpLabel = "";
      successMessage = { text: "Authenticator app added successfully.", wash: true };
      clearMessages();
    } catch (err) {
      totpSetupError = describeTotpSetupError(err);
    } finally {
      totpSetupLoading = false;
    }
  }

  function confirmRemoveTotp(credential: { id?: string; label?: string | null }) {
    totpRemoveTarget = credential;
    showTotpRemoveDialog = true;
  }

  async function handleRemoveTotp() {
    if (!totpRemoveTarget?.id) return;
    totpRemovingId = totpRemoveTarget.id;
    errorMessage = null;
    showTotpRemoveDialog = false;

    try {
      await totpRemoveCredential(totpRemoveTarget.id);
      successMessage = { text: "Authenticator removed.", wash: false };
      clearMessages();
    } catch (err) {
      errorMessage = describeSubmitError(err, "Failed to remove authenticator.");
    } finally {
      totpRemovingId = null;
      totpRemoveTarget = null;
    }
  }

  let clearTimer: ReturnType<typeof setTimeout> | undefined;

  // Restarted per message, so an earlier message's timer cannot cut a newer one short.
  function clearMessages() {
    clearTimeout(clearTimer);
    clearTimer = setTimeout(() => {
      successMessage = null;
      errorMessage = null;
    }, 3000);
  }
</script>

<svelte:head>
  <title>Account - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl p-3 @md:p-6 space-y-6">
  {#if user}
    <div class="flex items-center gap-3">
      <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
        <User class="h-6 w-6 text-primary" />
      </div>
      <div>
        <h1 class="text-2xl font-bold tracking-tight">Account</h1>
        <p class="text-muted-foreground">
          Manage your account and security settings
        </p>
      </div>
    </div>

    {#if recovered && !isSecurityLoading}
      <div
        class="flex items-start gap-3 rounded-md border border-primary/20 bg-primary/5 p-3"
        role="status"
        data-testid="recovered-notice"
      >
        <Info class="mt-0.5 h-4 w-4 shrink-0 text-primary" />
        <div class="flex-1 space-y-1 text-sm">
          {#if passkeyMarked}
            <p class="font-medium">You are back in your account.</p>
            <p class="text-muted-foreground">
              The passkey you just added is marked "Added just now". Remove any older sign-in
              method you no longer have, such as the passkey on a lost phone. Nothing is removed
              unless you remove it.
            </p>
          {:else}
            <p class="font-medium">Check your sign-in methods.</p>
            <p class="text-muted-foreground">
              Remove any sign-in method you no longer have, such as the passkey on a lost phone.
              Nothing is removed unless you remove it.
            </p>
          {/if}
        </div>
        <Button
          variant="ghost"
          size="sm"
          class="shrink-0"
          aria-label="Dismiss"
          onclick={() => (recovered = null)}
        >
          <X class="h-4 w-4" />
        </Button>
      </div>
    {/if}

    <!-- User Profile Card -->
    <UserProfileCard {user} />

    {#if errorMessage}
      <div
        class="flex items-start gap-3 rounded-md border border-destructive/20 bg-destructive/5 p-3"
      >
        <AlertTriangle class="mt-0.5 h-4 w-4 shrink-0 text-destructive" />
        <p class="text-sm text-destructive">{errorMessage}</p>
      </div>
    {/if}

    {#if successMessage}
      <SuccessBanner wash={successMessage.wash} icon={successMessage.icon}>{successMessage.text}</SuccessBanner>
    {/if}

    {#if isSecurityLoading}
      <Card.Root>
        <Card.Content class="flex items-center justify-center py-12">
          <Loader2 class="h-6 w-6 animate-spin text-muted-foreground" />
        </Card.Content>
      </Card.Root>
    {:else}
      {#if handedOff}
        <SignInGate reason="Sign in again to add or remove sign-in methods, see trusted devices, or make new recovery codes." />
      {/if}
      <!-- Section 1: Registered Passkeys -->
      <SecurityCredentialCard
        title="Passkeys"
        description="Passkeys provide secure, phishing-resistant authentication using your device's biometrics or security key."
        icon={Fingerprint}
        addLabel="Add passkey"
        credentials={credentials.map((c) => ({
          id: c.id ?? "",
          label: c.label,
          createdAt: c.createdAt,
          lastUsedAt: c.lastUsedAt,
        }))}
        isAdding={isRegistering}
        isRemoving={isRemoving !== null}
        removingId={isRemoving ?? undefined}
        justAddedId={recovered?.passkeyId}
        canRemove={canRemovePasskey}
        maxCredentials={maxPasskeys}
        readOnly={handedOff}
        onAdd={handleAddPasskey}
        onRemove={(cred) => confirmRemovePasskey(cred)}
      />

      <!-- Section 1b: Linked OIDC identities -->
      <LinkedOidcIdentities
        {primaryAuthFactorCount}
        justAddedId={recovered?.identityId}
        readOnly={handedOff}
      />

      <!-- Section 2: Authenticator Apps -->
      <SecurityCredentialCard
        title="Authenticator apps"
        description="Use an authenticator app like Google Authenticator or Authy to generate time-based one-time passwords for sign-in."
        icon={Smartphone}
        addLabel="Add authenticator"
        credentials={totpCredentials.map((c) => ({
          id: c.id ?? "",
          label: c.label,
          createdAt: c.createdAt,
          lastUsedAt: c.lastUsedAt,
        }))}
        isAdding={totpSetupLoading}
        isRemoving={totpRemovingId !== null}
        removingId={totpRemovingId ?? undefined}
        canRemove={true}
        maxCredentials={maxTotpCredentials}
        readOnly={handedOff}
        onAdd={handleStartTotpSetup}
        onRemove={(cred) => confirmRemoveTotp(cred)}
      />

      <!-- A device is trusted in place of the authenticator code, so without an authenticator
           there is nothing to list. Listing them is the person's own sign-in's to do. -->
      {#if totpCredentials.length > 0 && !handedOff}
        <TrustedDevices />
      {/if}

      <!-- Not rendered where this site cannot send the confirming email, and the tenantless host has no site to send for. -->
      {#if page.data.tenantless !== true}
        <RecoveryEmailSection />
      {/if}

      <!-- Section 3: Recovery Codes -->
      <Card.Root>
        <Card.Header>
          <Card.Title class="flex items-center gap-2">
            <ShieldAlert class="h-5 w-5" />
            Recovery codes
          </Card.Title>
          <Card.Description>
            Recovery codes allow you to access your account if you lose all your
            passkeys. Store them in a safe place.
          </Card.Description>
        </Card.Header>
        <Card.Content class="space-y-4">
          {#if recoveryStatus}
            <div class="flex items-center justify-between">
              <div class="space-y-1">
                <p class="text-sm font-medium">
                  {#if remainingRecoveryCodes > 0}
                    {remainingRecoveryCodes} of {recoveryStatus.totalCodes} recovery
                    codes remaining
                  {:else if recoveryStatus.codesReset}
                    Your old recovery codes stopped working after a Nocturne
                    update. Generate new codes to keep a backup way to sign in.
                  {:else if recoveryStatus.hasCodes}
                    Every recovery code was used
                  {:else}
                    No recovery codes yet
                  {/if}
                </p>
                {#if remainingRecoveryCodes > 0}
                  <p class="text-xs text-muted-foreground">
                    Each code can only be used once.
                  </p>
                {/if}
              </div>
              <Badge
                variant={remainingRecoveryCodes > 2
                  ? "secondary"
                  : "destructive"}
              >
                {remainingRecoveryCodes > 0
                  ? `${remainingRecoveryCodes} remaining`
                  : "None"}
              </Badge>
            </div>
          {/if}

          {#if !handedOff}
          <Separator />

          <Button
            variant="outline"
            disabled={isRegenerating}
            onclick={() => (showRegenerateDialog = true)}
          >
            {#if isRegenerating}
              <Loader2 class="mr-1.5 h-4 w-4 animate-spin" />
            {:else}
              <RefreshCw class="mr-1.5 h-4 w-4" />
            {/if}
            {recoveryStatus?.hasCodes
              ? "Regenerate recovery codes"
              : "Generate recovery codes"}
          </Button>
          {/if}
        </Card.Content>
      </Card.Root>

      <!-- A tenantless host admits the account page but not the sessions endpoint. -->
      {#if page.data.tenantless !== true}
        <ActiveSessions />
      {/if}

      <!-- Section 4: Recovery Mode Info -->
      <Card.Root>
        <Card.Header>
          <Card.Title variant="muted" class="flex items-center gap-2">
            <Server class="h-5 w-5" />
            Server-side account recovery
          </Card.Title>
        </Card.Header>
        <Card.Content>
          <div
            class="flex items-start gap-3 rounded-md border border-border bg-muted/30 p-4"
          >
            <Info class="mt-0.5 h-5 w-5 shrink-0 text-muted-foreground" />
            <div class="space-y-2">
              <p class="text-sm text-muted-foreground">
                If you lose all your passkeys and recovery codes, you can recover
                your account by setting the
                <code
                  class="rounded bg-muted px-1.5 py-0.5 text-xs font-mono text-foreground"
                >
                  NOCTURNE_RECOVERY_MODE
                </code>
                environment variable on your server.
              </p>
              <p class="text-sm text-muted-foreground">
                This enables a temporary recovery flow. You can register a new passkey with it. It requires physical access to the server environment.
              </p>
            </div>
          </div>
        </Card.Content>
      </Card.Root>
    {/if}
  {:else}
    <!-- Not logged in -->
    <div
      class="min-h-[70vh] flex flex-col items-center justify-center p-4 animate-in fade-in slide-in-from-bottom-4 duration-500"
    >
      <Card.Root class="w-full max-w-md text-center">
        <Card.Header class="pb-4 pt-8">
          <div
            class="mx-auto w-16 h-16 rounded-full bg-primary/10 flex items-center justify-center mb-6"
          >
            <User class="h-8 w-8 text-primary" />
          </div>
          <Card.Title class="text-2xl font-bold">Not signed in</Card.Title>
          <Card.Description class="mt-2">
            Sign in to access your account dashboard and manage your settings.
          </Card.Description>
        </Card.Header>
        <Card.Content class="pb-8">
          <Button
            href="/auth/login"
            size="lg"
            class="w-full @sm:w-auto min-w-[200px]"
          >
            <User class="mr-2 h-5 w-5" />
            Sign in with Nocturne
          </Button>
        </Card.Content>
      </Card.Root>
    </div>
  {/if}
</div>

<!-- Label Dialog (after passkey registration) -->
<Dialog.Root bind:open={showLabelDialog}>
  <Dialog.Content>
    <Dialog.Header>
      <Dialog.Title>Name your passkey</Dialog.Title>
      <Dialog.Description>
        Give this passkey a name to help you identify it later, for example "MacBook
        Touch ID" or "YubiKey 5".
      </Dialog.Description>
    </Dialog.Header>
    <div class="space-y-4 py-4">
      <div class="space-y-2">
        <Label for="passkey-label">Label (optional)</Label>
        <Input
          id="passkey-label"
          type="text"
          placeholder="e.g. MacBook Touch ID"
          bind:value={newPasskeyLabel}
        />
      </div>
    </div>
    <Dialog.Footer>
      <Button variant="outline" disabled={isSavingPasskey} onclick={skipPasskeyLabel}>
        Skip
      </Button>
      <Button disabled={isSavingPasskey} onclick={completePasskeyRegistration}>
        {#if isSavingPasskey}
          <Loader2 class="mr-1.5 h-4 w-4 animate-spin" />
        {/if}
        Save
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>

<!-- Remove Confirmation Dialog -->
<Dialog.Root bind:open={showRemoveDialog}>
  <Dialog.Content>
    <Dialog.Header>
      <Dialog.Title>Remove passkey</Dialog.Title>
      <Dialog.Description>
        Are you sure you want to remove "{removeTarget?.label ??
          "Unnamed passkey"}"? You will no longer be able to sign in with this
        passkey.
      </Dialog.Description>
    </Dialog.Header>
    <Dialog.Footer>
      <Button variant="outline" onclick={() => (showRemoveDialog = false)}>
        Cancel
      </Button>
      <Button variant="destructive" onclick={handleRemovePasskey}>
        Remove
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>

<!-- Regenerate Confirmation Dialog -->
<Dialog.Root bind:open={showRegenerateDialog}>
  <Dialog.Content>
    <Dialog.Header>
      <Dialog.Title>Regenerate recovery codes</Dialog.Title>
      <Dialog.Description>
        This will invalidate all existing recovery codes and generate new ones.
        Make sure to save the new codes in a safe place.
      </Dialog.Description>
    </Dialog.Header>
    <Dialog.Footer>
      <Button
        variant="outline"
        onclick={() => (showRegenerateDialog = false)}
      >
        Cancel
      </Button>
      <Button variant="destructive" onclick={handleRegenerateCodes}>
        Regenerate
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>

<!-- New Recovery Codes Dialog -->
<Dialog.Root bind:open={showNewCodesDialog}>
  <Dialog.Content
    class="max-w-md"
    showClose={false}
    escapeKeydownBehavior="ignore"
    interactOutsideBehavior="ignore"
  >
    <Dialog.Header>
      <Dialog.Title>New recovery codes</Dialog.Title>
    </Dialog.Header>
    <RecoveryCodes
      codes={newRecoveryCodes}
      onContinue={() => {
        showNewCodesDialog = false;
        newRecoveryCodes = [];
      }}
      continueLabel="Done"
    />
  </Dialog.Content>
</Dialog.Root>

<TotpSetupDialog
  bind:open={showTotpSetup}
  qrDataUrl={totpQrDataUrl ?? ""}
  secret={totpSetupData?.base32Secret ?? ""}
  bind:verifyCode={totpVerifyCode}
  bind:label={totpLabel}
  bind:loading={totpSetupLoading}
  bind:error={totpSetupError}
  onVerify={handleCompleteTotpSetup}
  onCancel={() => {
    showTotpSetup = false;
    totpSetupData = null;
    totpQrDataUrl = null;
    totpVerifyCode = "";
    totpLabel = "";
    totpSetupError = null;
  }}
/>

<!-- TOTP Remove Confirmation Dialog -->
<Dialog.Root bind:open={showTotpRemoveDialog}>
  <Dialog.Content>
    <Dialog.Header>
      <Dialog.Title>Remove authenticator</Dialog.Title>
      <Dialog.Description>
        Are you sure you want to remove "{totpRemoveTarget?.label ??
          "Unnamed authenticator"}"? You will no longer be able to sign in with
        this authenticator app. This also removes your trusted devices.
      </Dialog.Description>
    </Dialog.Header>
    <Dialog.Footer>
      <Button variant="outline" onclick={() => (showTotpRemoveDialog = false)}>
        Cancel
      </Button>
      <Button variant="destructive" onclick={handleRemoveTotp}>
        Remove
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
