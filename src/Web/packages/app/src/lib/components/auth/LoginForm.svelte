<script lang="ts">
  import { untrack, type ComponentProps } from "svelte";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import * as InputGroup from "#lib/components/ui/input-group/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import Fingerprint from "@lucide/svelte/icons/fingerprint-pattern";
  import User from "@lucide/svelte/icons/user";
  import KeyRound from "@lucide/svelte/icons/key-round";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import ShieldAlert from "@lucide/svelte/icons/shield-alert";
  import * as InputOTP from "#lib/components/ui/input-otp/index.js";
  import { FormError, FormField, useSubmission } from "#lib/forms/index.js";
  import { signInFailedError } from "#lib/forms/submit-messages.svelte.js";
  import type { OidcProviderInfo, PasskeyLoginCompleteResponse } from "@nocturne/api-client";
  import { WebAuthnAbortService } from "@simplewebauthn/browser";
  import {
    getOidcProviders,
    signInWithAuthenticator,
    signInWithRecoveryCode,
  } from "#routes/(unauthenticated)/auth/auth.remote.js";
  import {
    discoverableLoginOptions,
    loginOptions,
  } from "#lib/api/generated/passkeys.generated.remote.js";
  import { getTrustedDevicePolicy } from "#lib/api/generated/totps.generated.remote.js";
  import { goToReturnUrl } from "#lib/navigation/return-url.js";
  import { plural } from "#lib/utils/plural.js";
  import { goto, invalidateAll } from "$app/navigation";
  import { page } from "$app/state";
  import FirstRecoveryCodes from "./FirstRecoveryCodes.svelte";
  import { describePasskeyError } from "./passkey-errors";
  import {
    offerPasskeyInAutofill,
    runPasskeyAssertion,
    type CeremonyOptionsResponse,
  } from "./passkey-login";
  import { completePasskeySignIn, settleSignIn } from "./sign-in-result";
  import { lateSignIn } from "./late-sign-in.svelte";
  import { brandColors } from "./brand-colors";
  import { isLastUsed, isLastUsedChoice, withLastUsedFirst } from "./last-sign-in";
  import { choiceKey, choiceQuery } from "./provider-choice";
  import { signInMethodLabels } from "./labels";

  interface Props {
    returnUrl?: string;
    /**
     * Runs once the session is in place and every load has refreshed. The form stays busy until it
     * settles.
     */
    onSuccess?: () => void | Promise<void>;
    /**
     * Whether this page is served on a host that resolves no tenant. Passkeys and recovery codes
     * are checked against a resolved tenant's members, so on such a host only the identity-provider
     * path can start a sign-in and it is the only one offered.
     */
    tenantless?: boolean;
    /** A step-up token from an identity-provider sign-in that still needs the authenticator code. */
    pendingStepUpToken?: string;
    /**
     * Told when a passkey sign-in, an authenticator-code submission or a recovery-code submission
     * starts and stops being in flight, and while first recovery codes show. A dialog that holds
     * the form must not close in between: the request finishes whether or not the form is still
     * there, and the codes are shown nowhere else. Told false when the form unmounts.
     */
    onBusyChange?: (busy: boolean) => void;
    /**
     * Told when an accepted recovery code takes the page to the enrolment page. The person is not
     * signed in, so `onSuccess` does not run.
     */
    onLeave?: () => void;
  }

  let {
    returnUrl = "/",
    onSuccess,
    tenantless = false,
    pendingStepUpToken,
    onBusyChange,
    onLeave,
  }: Props = $props();

  const oidcQuery = getOidcProviders();

  /**
   * The method that last completed a sign-in on this browser, read from the cookie the API wrote
   * (see `last-sign-in.ts`). It decides which control leads, so that someone who signs in with an
   * identity provider is not shown the passkey button first every time.
   */
  const lastSignIn = $derived(page.data.lastSignIn ?? null);

  const providers = $derived(oidcQuery.current?.providers ?? []);
  const hasOidc = $derived((oidcQuery.current?.enabled ?? false) && providers.length > 0);
  const orderedProviders = $derived(withLastUsedFirst(providers, lastSignIn));
  /** Whether an identity provider leads the form, ahead of the passkey controls. */
  const providerFirst = $derived(
    isLastUsedChoice(lastSignIn, orderedProviders[0], orderedProviders)
  );
  const passkeyLastUsed = $derived(isLastUsed(lastSignIn, "passkey"));

  /** How long the API trusts a device for. 0 when it does not offer to, so nothing is shown. */
  const trustPolicyQuery = getTrustedDevicePolicy();
  const trustDays = $derived(trustPolicyQuery.current?.days ?? 0);
  let trustDevice = $state(false);

  // UI mode
  type LoginMode = "default" | "username" | "recovery" | "totp" | "recovery-codes";
  let mode = $state<LoginMode>(untrack(() => (pendingStepUpToken ? "totp" : "default")));
  let isLoading = $state(false);
  let finishing = $state(false);
  let isRedirecting = $state(false);
  let selectedProvider = $state<string | null>(null);

  /**
   * Errors from the two passkey ceremonies. The code-based forms carry their own errors on the
   * remote form's fields.
   */
  let passkeyError = $state<string | null>(null);

  const recovery = useSubmission({ fallback: signInFailedError() });
  const authenticator = useSubmission({ fallback: signInFailedError() });

  // Browser support
  let passkeysSupported = $state(
    typeof window !== "undefined" && window.PublicKeyCredential !== undefined
  );

  // Form fields
  let username = $state("");
  let totpCode = $state("");
  /** Submitted from the code field's onComplete, so a full code submits itself. */
  let totpFormEl = $state<HTMLFormElement | null>(null);
  /**
   * Proof from the API that the passkey or identity-provider step succeeded. The authenticator code
   * is a second factor, so it is only accepted alongside this token.
   */
  let stepUpToken = $state(untrack(() => pendingStepUpToken ?? ""));

  let issuedRecoveryCodes = $state<string[]>([]);

  const busy = $derived(
    isLoading ||
      finishing ||
      signInWithRecoveryCode.pending > 0 ||
      signInWithAuthenticator.pending > 0 ||
      mode === "recovery-codes"
  );

  $effect(() => onBusyChange?.(busy));
  $effect(() => () => onBusyChange?.(false));

  /** Set once the person saves the codes the form shows, so the teardown does not hand them on. */
  let codesSaved = false;

  /**
   * Set when the form unmounts. A sign-in that completes after that still has its session cookies,
   * which the server already issued, but must not run `onSuccess` or navigate: the visitor left, or
   * a dialog reopened with a different form. It goes to {@link lateSignIn} instead, and so do codes
   * on screen that the person has not saved.
   */
  let destroyed = false;
  $effect(() => () => {
    destroyed = true;
    if (mode === "recovery-codes" && !codesSaved) void lateSignIn.land(issuedRecoveryCodes);
  });

  async function finishAuthenticatorSignIn() {
    // Only a successful enhanced submit gets here, and the server answers every one with the codes.
    const { recoveryCodes } = signInWithAuthenticator.result!;
    if (destroyed) return lateSignIn.land(recoveryCodes);
    if (recoveryCodes.length > 0) {
      issuedRecoveryCodes = recoveryCodes;
      mode = "recovery-codes";
      return;
    }
    await finishSignIn();
  }

  /** A spent recovery code holds a recovery session, not a sign-in, so it never runs `onSuccess`. */
  async function finishRecoverySignIn() {
    // Only a successful enhanced submit gets here, and the server answers every one with the address.
    const { enrolment } = signInWithRecoveryCode.result!;
    if (destroyed) return lateSignIn.holdRecoveryEnrolment(enrolment);
    onLeave?.();
    // eslint-disable-next-line svelte/no-navigation-without-resolve -- a resolved route plus its query
    await goto(enrolment);
  }

  function saveCodesAndFinish() {
    codesSaved = true;
    return finishSignIn();
  }

  async function finishSignIn() {
    if (destroyed) return;
    if (onSuccess) {
      finishing = true;
      try {
        await invalidateAll();
        if (destroyed) return;
        await onSuccess();
      } finally {
        finishing = false;
      }
    } else {
      await goToReturnUrl(returnUrl, { refreshAll: true });
    }
  }

  async function handleAuthResult(result: PasskeyLoginCompleteResponse) {
    const outcome = await settleSignIn(result);

    if (destroyed) {
      if (outcome.state === "signed-in") await lateSignIn.land(outcome.recoveryCodes);
      return;
    }

    if (outcome.state === "refused") {
      passkeyError = outcome.message;
      return;
    }

    // No session yet: collect the authenticator code and finish there.
    if (outcome.state === "second-factor") {
      stepUpToken = outcome.stepUpToken;
      totpCode = "";
      authenticator.clear();
      mode = "totp";
      return;
    }

    if (outcome.recoveryCodes.length > 0) {
      issuedRecoveryCodes = outcome.recoveryCodes;
      mode = "recovery-codes";
      return;
    }

    await finishSignIn();
  }

  /**
   * A passkey sign-in the visitor asked for by pressing a button, so a failure is theirs to see.
   * The WebAuthn ceremony runs in the browser, which is why neither entry point has a server-side
   * counterpart that works without JavaScript.
   */
  async function signInWithPasskey(requestOptions: () => Promise<CeremonyOptionsResponse>) {
    isLoading = true;
    passkeyError = null;

    try {
      await handleAuthResult(await runPasskeyAssertion(requestOptions, completePasskeySignIn));
    } catch (err) {
      console.error("Passkey sign-in failed:", err);
      passkeyError = describePasskeyError(err, "login");
    } finally {
      isLoading = false;
    }
  }

  /** Discoverable ("just tap the button") passkey sign-in. */
  async function handleDiscoverableLogin(event: SubmitEvent) {
    event.preventDefault();
    await signInWithPasskey(discoverableLoginOptions);
  }

  /** Username-first passkey sign-in. */
  async function handleUsernameLogin(event: SubmitEvent) {
    event.preventDefault();
    await signInWithPasskey(() => loginOptions({ username: username.trim() }));
  }

  /**
   * While the username field is on screen, offer the passkey in the browser's own autofill dropdown
   * rather than making the visitor press anything. The challenge has to be requested before they
   * touch the field, so this starts on the way in and is abandoned on the way out: a browser allows
   * only one WebAuthn request at a time, and a stale one would swallow the explicit buttons. Silent
   * throughout — a browser without conditional mediation, and a dropdown nobody used, are both just
   * the ordinary form.
   */
  $effect(() => {
    if (mode !== "username" || tenantless || !passkeysSupported) return;

    void offerPasskeyInAutofill(async () => {
      let submitted = false;
      try {
        await handleAuthResult(
          await runPasskeyAssertion(
            discoverableLoginOptions,
            (assertion) => {
              submitted = true;
              isLoading = true;
              return completePasskeySignIn(assertion);
            },
            true
          )
        );
      } finally {
        if (submitted) isLoading = false;
      }
    }).catch(() => {});

    return () => WebAuthnAbortService.cancelCeremony();
  });

  function loginWithProvider(provider: OidcProviderInfo) {
    isRedirecting = true;
    selectedProvider = choiceKey(provider);

    const params = new URLSearchParams({
      ...choiceQuery(provider),
      ...(returnUrl && returnUrl !== "/" ? { returnUrl } : {}),
    });

    window.location.href = `/api/auth/oidc/login?${params.toString()}`;
  }

  function switchMode(newMode: LoginMode) {
    mode = newMode;
    passkeyError = null;
    recovery.clear();
    authenticator.clear();
    // Leaving the authenticator step abandons the passkey step it belonged to.
    if (newMode !== "totp") {
      stepUpToken = "";
      totpCode = "";
      trustDevice = false;
    }
  }
</script>

{#snippet providerIcon(name: string | undefined)}
  {#if name && name.toLowerCase().includes("google")}
    <img
      src="/logos/google.webp"
      alt=""
      class="mr-2 h-4 w-4 shrink-0 object-contain"
      aria-hidden="true"
    />
  {:else if name && name.toLowerCase().includes("apple")}
    <!-- A mask, so the logo takes the button's text color: Apple's button is black. -->
    <span
      class="mr-2 h-4 w-4 shrink-0 bg-current [mask:url(/logos/apple.svg)_center/contain_no-repeat]"
      aria-hidden="true"
    ></span>
  {:else if name && name.toLowerCase().includes("github")}
    <img
      src="/logos/github.png"
      alt=""
      class="mr-2 h-4 w-4 shrink-0 object-contain"
      aria-hidden="true"
    />
  {:else if name && name.toLowerCase().includes("discord")}
    <img
      src="/logos/discord.png"
      alt=""
      class="mr-2 h-4 w-4 shrink-0 object-contain"
      aria-hidden="true"
    />
  {:else}
    <ExternalLink class="mr-2 h-4 w-4" />
  {/if}
{/snippet}

{#snippet lastUsedBadge()}
  <Badge variant="secondary" size="sm" class="ml-2">Last used</Badge>
{/snippet}

{#snippet divider(label: string)}
  <div class="relative">
    <div class="absolute inset-0 flex items-center">
      <span class="w-full border-t"></span>
    </div>
    <div class="relative flex justify-center text-xs uppercase">
      <span class="bg-background px-2 text-muted-foreground">{label}</span>
    </div>
  </div>
{/snippet}

{#snippet passkeyButtons()}
  <!-- Primary: discoverable passkey sign-in. Needs JavaScript for the
       WebAuthn ceremony, so there is no server-side counterpart. -->
  <form onsubmit={handleDiscoverableLogin}>
    <Button
      type="submit"
      data-testid="passkey-sign-in"
      class="w-full"
      size="lg"
      disabled={isLoading || isRedirecting || !passkeysSupported}
    >
      {#if isLoading}
        <Loader2 class="mr-2 h-5 w-5 animate-spin" />
        Waiting for passkey...
      {:else}
        <Fingerprint class="mr-2 h-5 w-5" />
        {signInMethodLabels.passkey}
        {#if passkeyLastUsed}{@render lastUsedBadge()}{/if}
      {/if}
    </Button>
  </form>

  <!-- Secondary: username-based sign-in -->
  <Button
    variant="outline"
    class="w-full"
    disabled={isLoading || isRedirecting || !passkeysSupported}
    onclick={() => switchMode("username")}
  >
    <User class="mr-2 h-4 w-4" />
    {signInMethodLabels.username}
  </Button>
{/snippet}

{#snippet providerButtons()}
  <div class="space-y-3">
    {#each orderedProviders as provider (choiceKey(provider))}
      {@const brand = brandColors(provider)}
      <Button
        variant={brand ? "brand" : "outline"}
        {brand}
        size="lg"
        class="w-full relative"
        disabled={isLoading || isRedirecting || !provider.id}
        onclick={() => provider.id && loginWithProvider(provider)}
      >
        {#if isRedirecting && selectedProvider === choiceKey(provider)}
          <Loader2 class="mr-2 h-4 w-4 animate-spin" />
          Redirecting...
        {:else}
          {@render providerIcon(provider.name)}
          Sign in with {provider.name}
          {#if isLastUsedChoice(lastSignIn, provider, orderedProviders)}
            {@render lastUsedBadge()}
          {/if}
        {/if}
      </Button>
    {/each}
  </div>
{/snippet}

{#snippet otherMethodLinks()}
  <Button
    variant="link"
    size="inline-xs"
    onclick={() => switchMode("recovery")}
    disabled={isLoading}
  >
    {signInMethodLabels.recoveryCode}
  </Button>
{/snippet}

{#snippet backToSignIn(label: string)}
  <Button
    variant="link"
    size="inline-xs"
    onclick={() => switchMode("default")}
    disabled={isLoading}
  >
    {label}
  </Button>
{/snippet}

{#if oidcQuery.loading}
  <div class="flex items-center justify-center p-8">
    <Loader2 class="h-8 w-8 animate-spin text-primary" />
  </div>
{:else}
  <div class="space-y-4">
    {#if tenantless && mode !== "totp"}
      <p class="text-sm text-muted-foreground">
        Passkeys, authenticator codes, and recovery codes are checked against one tenant, so they
        are used at that tenant's own web address.
        {#if !hasOidc}
          Open your tenant's address to sign in.
        {/if}
      </p>
    {/if}

    {#if !passkeysSupported && !tenantless}
      <div class="flex items-start gap-3 rounded-md border border-warning/30 bg-warning/5 p-3">
        <ShieldAlert class="mt-0.5 h-4 w-4 shrink-0 text-warning" />
        <p class="text-sm text-warning">
          Your browser does not support passkeys. Use a recovery code, or try a different browser.
          An authenticator app is a second step after a passkey, so it cannot get you in on its own.
        </p>
      </div>
    {/if}

    <FormError issues={passkeyError} focusOnShow />

    {#if mode === "default"}
      <!-- The method that last worked leads; everything else keeps its usual place. -->
      {#if providerFirst}
        {@render providerButtons()}
      {/if}

      {#if !tenantless}
        {#if providerFirst}
          {@render divider("Or continue with a passkey")}
        {/if}
        {@render passkeyButtons()}
      {/if}

      {#if hasOidc && !providerFirst}
        {#if !tenantless}
          {@render divider("Or continue with")}
        {/if}
        {@render providerButtons()}
      {/if}

      {#if !tenantless}
        <div class="flex flex-wrap justify-center gap-x-3 gap-y-1 text-xs">
          {@render otherMethodLinks()}
        </div>
      {/if}
    {:else if mode === "username"}
      <!-- Username-first passkey sign-in. JavaScript-only, as above. -->
      <form onsubmit={handleUsernameLogin} class="space-y-3">
        <FormField label="Username" id="username" required>
          {#snippet control(field)}
            <InputGroup.Root>
              <InputGroup.Addon>
                <User />
              </InputGroup.Addon>
              <InputGroup.Input
                {...field}
                name="username"
                type="text"
                placeholder="your-username"
                autocomplete="username webauthn"
                autocapitalize="none"
                spellcheck={false}
                autofocus
                bind:value={username}
                disabled={isLoading}
              />
            </InputGroup.Root>
          {/snippet}
        </FormField>

        <Button
          type="submit"
          class="w-full"
          disabled={isLoading || !username.trim() || !passkeysSupported}
        >
          {#if isLoading}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Waiting for passkey...
          {:else}
            <Fingerprint class="mr-2 h-4 w-4" />
            Continue with passkey
          {/if}
        </Button>
      </form>

      <div class="flex flex-wrap justify-between gap-x-3 gap-y-1 text-xs">
        {@render backToSignIn("Back")}
        <div class="flex gap-3">
          {@render otherMethodLinks()}
        </div>
      </div>
    {:else if mode === "recovery"}
      <!-- Recovery-code sign-in. Verified on the server, so this posts and works with
           JavaScript disabled. `updates()` stops SvelteKit refreshing every load after it. -->
      <form
        class="space-y-3"
        {...signInWithRecoveryCode.enhance(async ({ submit }) => {
          await recovery.run(() => submit().updates(), finishRecoverySignIn);
        })}
      >
        <FormError issues={recovery.error} focusOnShow />

        <FormField
          label="Username"
          id="recovery-username"
          required
          issues={signInWithRecoveryCode.fields.username.issues()}
        >
          {#snippet control(field)}
            <InputGroup.Root>
              <InputGroup.Addon>
                <User />
              </InputGroup.Addon>
              <InputGroup.Input
                {...field}
                name={signInWithRecoveryCode.fields.username.as("text").name}
                type="text"
                placeholder="your-username"
                autocomplete="username"
                autocapitalize="none"
                spellcheck={false}
                autofocus
                bind:value={username}
              />
            </InputGroup.Root>
          {/snippet}
        </FormField>

        <FormField
          label="Recovery code"
          id="recovery-code"
          required
          issues={signInWithRecoveryCode.fields.code.issues()}
        >
          {#snippet control(field)}
            <InputGroup.Root>
              <InputGroup.Addon>
                <KeyRound />
              </InputGroup.Addon>
              <InputGroup.Input
                {...field}
                name={signInWithRecoveryCode.fields.code.as("text").name}
                type="text"
                placeholder="XXXX-XXXX"
                class="font-mono"
                autocomplete="one-time-code"
                autocapitalize="characters"
                spellcheck={false}
              />
            </InputGroup.Root>
          {/snippet}
        </FormField>

        <Button type="submit" class="w-full" disabled={signInWithRecoveryCode.pending > 0}>
          {#if signInWithRecoveryCode.pending > 0}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Verifying...
          {:else}
            Verify recovery code
          {/if}
        </Button>
      </form>

      <div class="text-center">
        {@render backToSignIn("Back to sign in")}
      </div>
    {:else if mode === "totp"}
      <!-- Second step after a passkey or identity provider: the authenticator code, verified on the server.
           `updates()` stops SvelteKit refreshing every load after it: the form decides what to refresh. -->
      <form
        bind:this={totpFormEl}
        class="space-y-3"
        data-testid="authenticator-step"
        {...signInWithAuthenticator.enhance(async ({ submit }) => {
          await authenticator.run(() => submit().updates(), finishAuthenticatorSignIn);
        })}
      >
        <input {...signInWithAuthenticator.fields.stepUpToken.as("hidden", stepUpToken)} />

        <FormError issues={authenticator.error} focusOnShow />

        <p class="text-sm text-muted-foreground">
          Enter the current code from your authenticator app to finish signing in.
        </p>

        <!-- Above the code field: a complete code submits the form by itself. -->
        {#if trustDays > 0}
          <div class="flex items-start gap-2">
            <Checkbox
              id="totp-trust-device"
              class="mt-0.5"
              name={signInWithAuthenticator.fields.trustDevice.as("checkbox").name}
              aria-describedby="totp-trust-device-help"
              bind:checked={trustDevice}
            />
            <div class="space-y-1">
              <Label for="totp-trust-device">
                {plural(trustDays, ["Trust this device for # day", "Trust this device for # days"])}
              </Label>
              <p id="totp-trust-device-help" class="text-xs text-muted-foreground">
                You will not need a code on this device during that time. Select this only on a
                device that only you use.
              </p>
            </div>
          </div>
        {/if}

        <div class="space-y-2">
          <Label for="totp-code-input">Authenticator code</Label>
          <div class="flex justify-center">
            <InputOTP.Root
              name={signInWithAuthenticator.fields.code.as("text").name}
              inputId="totp-code-input"
              maxlength={6}
              bind:value={totpCode}
              onComplete={() => totpFormEl?.requestSubmit()}
            >
              {#snippet children({
                cells,
              }: {
                cells: ComponentProps<typeof InputOTP.Slot>["cell"][];
              })}
                <InputOTP.Group>
                  {#each cells.slice(0, 3) as cell, i (i)}
                    <InputOTP.Slot {cell} />
                  {/each}
                </InputOTP.Group>
                <InputOTP.Separator />
                <InputOTP.Group>
                  {#each cells.slice(3, 6) as cell, i (i)}
                    <InputOTP.Slot {cell} />
                  {/each}
                </InputOTP.Group>
              {/snippet}
            </InputOTP.Root>
          </div>
          {#each signInWithAuthenticator.fields.code.issues() ?? [] as issue, i (i)}
            <p role="alert" class="text-center text-sm text-destructive">
              {issue.message}
            </p>
          {/each}
        </div>

        <Button
          type="submit"
          class="w-full"
          disabled={signInWithAuthenticator.pending > 0 || !stepUpToken || totpCode.length !== 6}
        >
          {#if signInWithAuthenticator.pending > 0}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Verifying...
          {:else}
            <Smartphone class="mr-2 h-4 w-4" />
            Verify
          {/if}
        </Button>
      </form>

      <div class="text-center">
        {@render backToSignIn("Back to sign in")}
      </div>
    {:else if mode === "recovery-codes"}
      <FirstRecoveryCodes codes={issuedRecoveryCodes} onContinue={saveCodesAndFinish} />
    {/if}
  </div>
{/if}
