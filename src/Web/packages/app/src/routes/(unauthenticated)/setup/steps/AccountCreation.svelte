<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import Fingerprint from "@lucide/svelte/icons/fingerprint-pattern";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import UserPlus from "@lucide/svelte/icons/user-plus";
  import {
    startRegistration,
    type PublicKeyCredentialCreationOptionsJSON,
  } from "@simplewebauthn/browser";
  import { getAuthState, getOidcProviders } from "#routes/(unauthenticated)/auth/auth.remote.js";
  import { settleSignIn } from "#lib/components/auth/sign-in-result.js";
  import {
    setupOwnerOptions,
    setupOwnerComplete,
    setupOwnerOidc,
    validateSetupUsername,
  } from "../setup.remote";
  import { getAuthStatus } from "#lib/api/generated/passkeys.generated.remote.js";
  import { hardNavigate } from "#lib/navigation/hard-navigate.js";
  import { signInAddress } from "#lib/navigation/sign-in-address.js";
  import {
    describeSubmitError,
    errorStatus,
    FormError,
    FormField,
    useAvailability,
  } from "#lib/forms/index.js";
  import {
    describePasskeyError,
    parseCeremonyOptions,
  } from "#lib/components/auth/passkey-errors.js";
  import RecoveryCodes from "#lib/components/auth/RecoveryCodes.svelte";
  import OidcProviderButtons from "#lib/components/auth/OidcProviderButtons.svelte";
  import { choiceKey } from "#lib/components/auth/provider-choice.js";
  import type { OidcProviderInfo } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";

  let {
    onComplete,
    onAttempt,
  }: {
    onComplete: () => void;
    /** A new attempt to create the account started, so an earlier one's refusal is out of date. */
    onAttempt?: () => void;
  } = $props();

  // ── Remote data ───────────────────────────────────────────────────
  const authStateQuery = getAuthState();
  const oidcQuery = getOidcProviders();

  const isAuthenticated = $derived(authStateQuery.current?.isAuthenticated ?? false);
  const oidc = $derived(oidcQuery.current);
  // Nocturne Relay cannot make a site's owner: an owner signs in with a passkey first.
  const ownerProviders = $derived((oidc?.providers ?? []).filter((p) => !p.isNocturneRelay));
  const hasOidc = $derived(oidc?.enabled && ownerProviders.length > 0);

  // ── Auto-advance if already authenticated ─────────────────────────
  $effect(() => {
    if (isAuthenticated && !registrationComplete) {
      onComplete();
    }
  });

  // ── Shared form fields ───────────────────────────────────────────
  let displayName = $state("");
  let username = $state("");

  // ── Username validation ─────────────────────────────────────────────
  const normalizedUsername = $derived(username.trim().toLowerCase());

  const availability = useAvailability(
    () => normalizedUsername,
    (value) => validateSetupUsername({ username: value }),
    { label: "Username" }
  );

  const canSubmit = $derived(displayName.trim().length > 0 && availability.submittable);

  // ── OIDC login ───────────────────────────────────────────────────
  let isRedirecting = $state(false);
  let selectedProvider = $state<string | null>(null);
  let oidcError = $state<string | null>(null);

  async function loginWithProvider(provider: OidcProviderInfo) {
    const providerId = provider.id;
    if (!canSubmit || !providerId) return;
    isRedirecting = true;
    selectedProvider = choiceKey(provider);
    oidcError = null;
    onAttempt?.();

    try {
      const result = await setupOwnerOidc({
        username: username.trim().toLowerCase(),
        displayName: displayName.trim(),
        providerId,
      });
      window.location.href = result.authorizationUrl ?? "/setup";
    } catch (err) {
      console.error("Starting the external sign-in failed:", err);
      oidcError = describeSubmitError(
        err,
        "We could not start sign-in with that provider. Try again."
      );
      isRedirecting = false;
      selectedProvider = null;
    }
  }

  // ── Passkey registration ─────────────────────────────────────────
  let isRegistering = $state(false);
  let registrationComplete = $state(false);
  let recoveryCodes = $state<string[]>([]);
  let hasSession = $state(true);
  let passkeyError = $state<string | null>(null);
  let ownerSignInNeeded = $state(false);
  const loginUrl = signInAddress("/setup");

  /**
   * Setup closes when the owner's passkey is stored, and the API refuses another owner after that.
   * A failure past that point is finished by signing in with the passkey, which also gives the
   * owner their recovery codes, so another attempt here cannot help.
   */
  async function ownerPasskeyStored(err: unknown): Promise<boolean> {
    const status = errorStatus(err);
    if (status === undefined || (status < 500 && status !== 409)) return false;
    try {
      return (await getAuthStatus()).setupRequired === false;
    } catch {
      // Whether setup closed is unknown, so the owner may try again.
      return false;
    }
  }

  /**
   * Creates the owner account. The WebAuthn ceremony runs in the browser, so this step needs
   * JavaScript; the form gives it Enter-to-submit, the browser's required-field checks and
   * autofill.
   */
  async function handlePasskeyRegister(event: SubmitEvent) {
    event.preventDefault();
    if (!canSubmit || isRedirecting || isRegistering) return;
    isRegistering = true;
    passkeyError = null;
    onAttempt?.();

    try {
      const response = await setupOwnerOptions({
        username: username.trim().toLowerCase(),
        displayName: displayName.trim(),
      });
      const options = parseCeremonyOptions<PublicKeyCredentialCreationOptionsJSON>(
        response.options
      );
      const challengeToken = response.challengeToken ?? "";

      const attestation = await startRegistration({ optionsJSON: options });

      const result = await setupOwnerComplete({
        attestationResponseJson: JSON.stringify(attestation),
        challengeToken,
      });

      const outcome = await settleSignIn(result);
      if (outcome.state !== "signed-in") {
        ownerSignInNeeded = true;
        return;
      }

      registrationComplete = true;
      hasSession = outcome.hasSession;
      recoveryCodes = outcome.recoveryCodes;
    } catch (err) {
      console.error("Owner passkey registration failed:", err);
      if (await ownerPasskeyStored(err)) {
        ownerSignInNeeded = true;
        return;
      }
      passkeyError = describePasskeyError(
        err,
        "register",
        "We could not create your account. Try again."
      );
    } finally {
      isRegistering = false;
    }
  }

  // ── Combined error display ───────────────────────────────────────
  const errorMessage = $derived(passkeyError ?? oidcError);
</script>

<div class="@container flex flex-col items-center gap-10 px-4 py-8">
  <!-- Heading -->
  <div class="flex flex-col items-center gap-4 text-center">
    <h1
      class="font-brand font-hairline leading-tight tracking-tight text-foreground text-3xl @lg:text-4xl @min-[40rem]:text-5xl"
    >
      Create your <em class="not-italic font-light text-primary">account</em>.
    </h1>
    <p class="max-w-140 text-base leading-relaxed text-muted-foreground">
      Set up the owner account for your Nocturne instance. You will be the administrator.
    </p>
  </div>

  <!-- Form area -->
  <div class="w-full max-w-md">
    {#if registrationComplete}
      <div class="space-y-4">
        <div class="flex flex-col items-center gap-2 text-center">
          <div
            class="flex h-12 w-12 items-center justify-center rounded-full bg-success text-success-foreground"
          >
            <UserPlus class="h-6 w-6" />
          </div>
          <h2 class="text-lg font-semibold text-foreground">Account Created</h2>
          <p class="text-sm text-muted-foreground">Save your recovery codes before continuing.</p>
        </div>

        <RecoveryCodes
          codes={recoveryCodes}
          onContinue={hasSession ? onComplete : () => hardNavigate(loginUrl)}
          continueLabel={hasSession ? "Continue Setup" : "Sign in to continue setup"}
        />
      </div>
    {:else if ownerSignInNeeded}
      <div class="space-y-4 text-center" role="status">
        <p class="text-sm text-muted-foreground">
          Your passkey is saved, but setup did not finish. Sign in with the passkey you made to
          continue.
        </p>
        <Button class="w-full" size="lg" href={loginUrl}>Go to sign in</Button>
      </div>
    {:else if authStateQuery.loading}
      <div class="flex items-center justify-center py-12">
        <Loader2 class="h-8 w-8 animate-spin text-muted-foreground" />
      </div>
    {:else if !isAuthenticated}
      <form class="space-y-4" onsubmit={handlePasskeyRegister}>
        <FormError issues={errorMessage} focusOnShow />

        <!-- Shared form fields -->
        <FormField
          label="Display name"
          id="display-name"
          required
          labelVariant="muted"
          description="This is how you will appear to others."
        >
          {#snippet control(field)}
            <Input
              {...field}
              name="displayName"
              type="text"
              placeholder="Your name"
              autocomplete="name"
              autofocus
              bind:value={displayName}
              disabled={isRedirecting || isRegistering}
            />
          {/snippet}
        </FormField>

        <FormField
          label="Username"
          id="pk-username"
          required
          labelVariant="muted"
          issues={availability.error}
        >
          {#snippet control(field)}
            <Input
              {...field}
              name="username"
              type="text"
              placeholder="your-username"
              autocomplete="username"
              autocapitalize="none"
              spellcheck={false}
              minlength={3}
              bind:value={username}
              disabled={isRedirecting || isRegistering}
              valid={availability.valid && !availability.error}
            />
          {/snippet}
          {#snippet hint()}
            {#if availability.validating}
              <p class="text-xs text-muted-foreground">Checking availability...</p>
            {:else if availability.valid}
              <p class="flex items-center gap-1.5 text-xs text-success">
                <Check class="h-3 w-3" />
                Available
              </p>
            {:else}
              <p class="text-xs text-muted-foreground">
                3-32 characters: letters, numbers, dots, underscores, and hyphens.
              </p>
            {/if}
          {/snippet}
        </FormField>

        <!-- Auth method buttons -->
        {#if hasOidc && oidc}
          <OidcProviderButtons
            providers={ownerProviders}
            disabled={!canSubmit || isRedirecting || isRegistering}
            onLogin={loginWithProvider}
            {isRedirecting}
            {selectedProvider}
          />
        {/if}

        <Button
          type="submit"
          class="w-full"
          size="lg"
          disabled={!canSubmit || isRedirecting || isRegistering}
        >
          {#if isRegistering}
            <Loader2 class="mr-2 h-5 w-5 animate-spin" />
            Waiting for passkey...
          {:else}
            <Fingerprint class="mr-2 h-5 w-5" />
            Create account with passkey
          {/if}
        </Button>
      </form>
    {/if}
  </div>
</div>
