<script lang="ts">
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import { page } from "$app/state";
  import { AuthErrorCode } from "@nocturne/api-client";
  import { getAuthStatus } from "#lib/api/generated/passkeys.generated.remote.js";
  import RecoveryNextStep from "#lib/components/auth/RecoveryNextStep.svelte";
  import { resolve } from "$app/paths";

  // A refused recovery link carries the same codes as an ordinary sign-in, the provider's own
  // included, so the API marks the redirect. The refusal leaves the recovery session usable, and
  // the enrol screen answers for itself once that session has ended.
  const RECOVERY_FLOW = "recovery";

  // Get error details from URL params
  const rawError = $derived(page.url.searchParams.get("error") || AuthErrorCode.ServerError);
  const error = $derived(enumValue(AuthErrorCode, rawError));
  const sessionRequired = $derived(error === AuthErrorCode.RecoverySessionRequired);
  const offerEnrolScreen = $derived(page.url.searchParams.get("flow") === RECOVERY_FLOW);
  const authStatusQuery = getAuthStatus();
  const emailRecoveryOffered = $derived(authStatusQuery.current?.emailRecoveryOffered ?? false);

  /** Get a user-friendly error title based on error code */
  function getErrorTitle(code: AuthErrorCode | undefined): string {
    const titles: Record<AuthErrorCode, string> = {
      [AuthErrorCode.InvalidState]: "Session expired",
      [AuthErrorCode.ExpiredState]: "Session expired",
      [AuthErrorCode.InvalidIntent]: "Session expired",
      [AuthErrorCode.IdentityAlreadyLinked]: "Account already linked",
      [AuthErrorCode.AccessDenied]: "Access denied",
      [AuthErrorCode.InvalidRequest]: "Invalid request",
      [AuthErrorCode.UnauthorizedClient]: "Authorization error",
      [AuthErrorCode.UnsupportedResponseType]: "Configuration error",
      [AuthErrorCode.InvalidScope]: "Permission error",
      [AuthErrorCode.ServerError]: "Server error",
      [AuthErrorCode.TemporarilyUnavailable]: "Service unavailable",
      [AuthErrorCode.CallbackFailed]: "Authentication failed",
      [AuthErrorCode.ProviderError]: "Provider error",
      [AuthErrorCode.InvalidProvider]: "Provider not available",
      [AuthErrorCode.InvalidIssuer]: "Sign-in not verified",
      [AuthErrorCode.TokenExchangeFailed]: "Provider error",
      [AuthErrorCode.InvalidIdToken]: "Sign-in not verified",
      [AuthErrorCode.InvalidNonce]: "Sign-in not verified",
      [AuthErrorCode.SubjectNotFound]: "Account not found",
      [AuthErrorCode.LinkFailed]: "Account not linked",
      [AuthErrorCode.RecoverySessionRequired]: "Recovery ended",
      [AuthErrorCode.RelayConsentDeclined]: "Sign-in stopped",
      [AuthErrorCode.RelayNotLinked]: "New sign-ins paused",
      [AuthErrorCode.RelayPlanEnded]: "Nocturne Relay sign-in is not available",
      [AuthErrorCode.RelayUnavailable]: "Nocturne Relay sign-in is not available",
      [AuthErrorCode.RelayDenied]: "Access denied",
      [AuthErrorCode.RelayPasskeyRequired]: "Passkey necessary",
      [AuthErrorCode.RelayError]: "Nocturne Relay sign-in failed",
    };
    return (code && titles[code]) || "Authentication error";
  }

  /** The sentence under the title. The page words it, so a link cannot carry its own text here. */
  function getDescription(code: AuthErrorCode | undefined): string {
    const descriptions: Record<AuthErrorCode, string> = {
      [AuthErrorCode.InvalidState]: "The sign-in request is not valid or has expired.",
      [AuthErrorCode.ExpiredState]: "The time to finish the sign-in ended.",
      [AuthErrorCode.InvalidIntent]: "The sign-in request is not valid or has expired.",
      [AuthErrorCode.IdentityAlreadyLinked]:
        "This provider account is linked to another Nocturne user.",
      [AuthErrorCode.AccessDenied]: "The sign-in was not allowed.",
      [AuthErrorCode.InvalidRequest]: "The sign-in request is not valid.",
      [AuthErrorCode.UnauthorizedClient]: "The sign-in request is not allowed.",
      [AuthErrorCode.UnsupportedResponseType]: "The sign-in provider is not configured correctly.",
      [AuthErrorCode.InvalidScope]: "The sign-in requested a permission that is not valid.",
      [AuthErrorCode.ServerError]: "The server could not finish the sign-in.",
      [AuthErrorCode.TemporarilyUnavailable]: "The sign-in service is not available now.",
      [AuthErrorCode.CallbackFailed]: "The sign-in did not finish.",
      [AuthErrorCode.ProviderError]: "The sign-in provider returned an error.",
      [AuthErrorCode.InvalidProvider]: "You cannot sign in with this provider now.",
      [AuthErrorCode.InvalidIssuer]:
        "The answer did not come from the sign-in provider that you selected.",
      [AuthErrorCode.TokenExchangeFailed]:
        "Nocturne could not complete the sign-in with the provider.",
      [AuthErrorCode.InvalidIdToken]:
        "Nocturne could not verify the answer from the sign-in provider.",
      [AuthErrorCode.InvalidNonce]:
        "The answer from the sign-in provider does not belong to this sign-in.",
      [AuthErrorCode.SubjectNotFound]: "The account for this sign-in does not exist.",
      [AuthErrorCode.LinkFailed]: "Nocturne could not link the provider account.",
      [AuthErrorCode.RecoverySessionRequired]: "The recovery session has ended.",
      [AuthErrorCode.RelayConsentDeclined]:
        "The sign-in through Nocturne Relay was stopped on the consent page.",
      [AuthErrorCode.RelayNotLinked]:
        "This server does not accept new Nocturne Relay sign-ins now.",
      [AuthErrorCode.RelayPlanEnded]: "The Nocturne Relay plan of this server has ended.",
      [AuthErrorCode.RelayUnavailable]: "Nocturne Relay cannot sign you in now.",
      [AuthErrorCode.RelayDenied]: "The account provider refused the sign-in.",
      [AuthErrorCode.RelayPasskeyRequired]:
        "An owner must add a passkey before they link Nocturne Relay sign-in.",
      [AuthErrorCode.RelayError]: "Nocturne Relay refused the sign-in.",
    };
    return (code && descriptions[code]) || "The sign-in did not finish.";
  }

  /** Get a user-friendly suggestion based on error code */
  function getSuggestion(code: AuthErrorCode | undefined): string {
    const suggestions: Partial<Record<AuthErrorCode, string>> = {
      [AuthErrorCode.InvalidState]:
        "The sign-in state did not match. Your session possibly expired. Try again.",
      [AuthErrorCode.ExpiredState]: "You did not finish at the provider in time. Try again.",
      [AuthErrorCode.InvalidIntent]:
        "This request was started for a different action. Start again.",
      [AuthErrorCode.IdentityAlreadyLinked]:
        "This provider account is already linked to another Nocturne user. If this is your account, sign in with that provider directly.",
      [AuthErrorCode.AccessDenied]:
        "If you do not have permission to access this resource, contact your administrator.",
      [AuthErrorCode.InvalidRequest]:
        "There was a problem with the authentication request. Try again.",
      [AuthErrorCode.CallbackFailed]:
        "The authentication process was interrupted. Try signing in again.",
      [AuthErrorCode.ProviderError]:
        "There was an issue with the authentication provider. Try again later.",
      [AuthErrorCode.InvalidProvider]:
        "This provider is not available now. Use a different sign-in method, or contact your administrator.",
      [AuthErrorCode.InvalidIssuer]:
        "Start again. If the problem continues, contact your administrator.",
      [AuthErrorCode.TokenExchangeFailed]:
        "Try again. If the problem continues, ask your administrator to check the settings of this provider.",
      [AuthErrorCode.InvalidIdToken]:
        "Try again. If the problem continues, ask your administrator to check the settings of this provider.",
      [AuthErrorCode.InvalidNonce]:
        "Start again. If the problem continues, contact your administrator.",
      [AuthErrorCode.LinkFailed]:
        "Try linking again. If the problem continues, contact your administrator.",
      [AuthErrorCode.RelayConsentDeclined]:
        "You stopped the sign-in on the Nocturne Relay consent page. To sign in through Nocturne Relay, try again and accept. You can also sign in with a passkey.",
      [AuthErrorCode.RelayNotLinked]:
        "The Nocturne Relay plan of this server is in its grace period. During this period, only people who signed in through Nocturne Relay before can sign in with it. You cannot link it until the plan is paid again. Sign in with a passkey or with a different sign-in method.",
      [AuthErrorCode.RelayPlanEnded]:
        "The Nocturne Relay plan of this server has ended. Sign in with a passkey or with a different sign-in method.",
      [AuthErrorCode.RelayUnavailable]:
        "Nocturne Relay cannot sign you in now. Sign in with a passkey, or try again later.",
      [AuthErrorCode.RelayDenied]:
        "The account provider refused the sign-in. Make sure that you use the correct account, then try again.",
      [AuthErrorCode.RelayPasskeyRequired]:
        "You own a site. Add a passkey to your account before you link Nocturne Relay sign-in, then try again.",
      [AuthErrorCode.RelayError]:
        "Nocturne Relay refused the sign-in. Sign in with a passkey, or try again later.",
    };
    return (
      (code && suggestions[code]) ||
      "Try signing in again. If the problem continues, contact your administrator."
    );
  }
</script>

<svelte:head>
  <title>Authentication error - Nocturne</title>
</svelte:head>

<div class="flex min-h-screen items-center justify-center bg-background p-4">
  <Card.Root class="w-full max-w-md">
    <Card.Header class="space-y-1 text-center">
      <div
        class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-destructive/10"
      >
        <AlertTriangle class="h-6 w-6 text-destructive" />
      </div>
      <Card.Title class="text-2xl font-bold">
        {getErrorTitle(error)}
      </Card.Title>
      <Card.Description>
        {getDescription(error)}
      </Card.Description>
    </Card.Header>

    <Card.Content class="space-y-4">
      <div class="rounded-lg border border-muted bg-muted/50 p-4">
        {#if sessionRequired}
          <p class="text-sm text-muted-foreground">
            The recovery session has ended. Start again with a new link or code.
          </p>
          <RecoveryNextStep {emailRecoveryOffered} />
        {:else}
          <p class="text-sm text-muted-foreground">
            {getSuggestion(error)}
          </p>
        {/if}
      </div>

      <div class="flex flex-col gap-2">
        <Button href="/auth/login" class="w-full">
          <RefreshCw class="mr-2 h-4 w-4" />
          Try again
        </Button>
        {#if offerEnrolScreen}
          <Button href={resolve("auth/recovery/passkey")} variant="outline" class="w-full">
            Back to add a way to sign in
          </Button>
        {/if}
        <Button href="/" variant="outline" class="w-full">
          <ArrowLeft class="mr-2 h-4 w-4" />
          Return home
        </Button>
      </div>
    </Card.Content>

    <Card.Footer class="flex flex-col space-y-2">
      <div class="text-center text-xs text-muted-foreground">
        {#if error}
          <p>
            Error code:
            <code class="bg-muted px-1 py-0.5 rounded break-all">
              {rawError}
            </code>
          </p>
        {/if}
      </div>
    </Card.Footer>
  </Card.Root>
</div>
