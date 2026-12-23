<script lang="ts">
  import { platformName } from "@nocturne/bot/platform-names";
  import { page } from "$app/state";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { signInAddress } from "#lib/navigation/sign-in-address.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { getBotAuthorizeContext, buildTenantRedirectUrl } from "../bot.remote";
  import { getPending, claimLink } from "#lib/api/generated/chatIdentities.generated.remote.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { redeemRetryMessage } from "#lib/components/auth/redeem-retry.svelte.js";
  import RetryLinkButton from "#lib/components/auth/RetryLinkButton.svelte";

  // Read state token from URL
  const stateToken = $derived(page.url.searchParams.get("state") ?? "");
  const handedOff = $derived(isHandedOffSession());

  // Get context (apex vs tenant)
  const contextQuery = getBotAuthorizeContext();
  const context = $derived(contextQuery.current);

  // On tenant subdomain, validate the pending token
  const pendingQuery = $derived(
    context?.mode === "tenant" && stateToken ? getPending(stateToken) : null
  );
  retainQuery(() => pendingQuery);
  const pending = $derived(pendingQuery?.current);
  const pendingError = $derived(pendingQuery?.error);

  // Determine mode
  const mode = $derived.by(() => {
    if (!stateToken) return "error" as const;
    if (!context) return "loading" as const;
    if (context.mode === "slug-prompt") return "slug-prompt" as const;
    if (pendingError) return "error" as const;
    if (!pending) return "loading" as const;
    return "confirm" as const;
  });

  const retryReason = $derived(
    pendingError
      ? redeemRetryMessage(
          pendingError,
          "Nocturne could not check the link. Wait a minute and try again."
        )
      : null
  );

  const errorMessage = $derived.by(() => {
    if (!stateToken) return "Missing state token.";
    if (retryReason) return retryReason;
    if (pendingError)
      return "This link is expired or invalid. Run /connect in your chat app again.";
    return "";
  });

  // Slug prompt form state
  let slug = $state("");
  let slugError = $state<string | null>(null);
  let isSubmittingSlug = $state(false);

  // Claim form state
  let isClaiming = $state(false);
  let claimError = $state<string | null>(null);

  const returnUrl = $derived(mode === "confirm" ? `/auth/bot/authorize?state=${stateToken}` : "/");
  const signInUrl = $derived(signInAddress(returnUrl));

  async function handlePickTenant() {
    isSubmittingSlug = true;
    slugError = null;
    try {
      const result = await buildTenantRedirectUrl({ slug, stateToken });
      if ("error" in result && result.error) {
        slugError = result.error;
      } else if ("url" in result && result.url) {
        window.location.href = result.url;
        return; // Don't reset loading state - we're navigating away
      }
    } catch (err) {
      slugError = describeSubmitError(err, "Failed to build redirect URL.");
    }
    isSubmittingSlug = false;
  }

  async function handleClaim() {
    isClaiming = true;
    claimError = null;
    try {
      await claimLink({ token: stateToken });
      goto(resolve("auth/bot/authorize/done"));
    } catch (err) {
      confirmIdentity.askAfterRefusal(err);
      const status = errorStatus(err);
      claimError =
        status === 409
          ? "This chat account is already linked to another member."
          : status === 400
            ? "This link is expired or invalid. Run /connect in your chat app again."
            : describeSubmitError(err, "Failed to link account. Try again.");
      isClaiming = false;
    }
  }
</script>

{#if mode === "loading"}
  <div class="flex items-center justify-center min-h-screen">
    <Loader2 class="h-8 w-8 animate-spin text-muted-foreground" />
  </div>
{:else if mode === "error"}
  <div
    class="flex flex-col items-center justify-center min-h-screen gap-4 p-6 text-center"
    aria-live="polite"
  >
    <h1 class="text-2xl font-bold">
      {retryReason ? "Could not open the link" : "Cannot complete this link"}
    </h1>
    <p class="text-destructive max-w-md">{errorMessage}</p>
    {#if retryReason}
      <RetryLinkButton query={pendingQuery} />
    {/if}
  </div>
{:else if mode === "slug-prompt"}
  <div class="flex flex-col items-center justify-center min-h-screen gap-4 p-6">
    <h1 class="text-2xl font-bold">Which Nocturne instance?</h1>
    <p class="text-muted-foreground max-w-md text-center">
      Enter the slug of the Nocturne instance that you want to link your chat account to.
    </p>
    {#if slugError}
      <p class="text-destructive">{slugError}</p>
    {/if}
    <form
      onsubmit={(e) => {
        e.preventDefault();
        handlePickTenant();
      }}
      class="flex flex-col gap-3 w-full max-w-sm"
    >
      <label class="flex flex-col gap-1">
        <span class="text-sm font-medium">Instance slug</span>
        <Input
          type="text"
          bind:value={slug}
          required
          pattern={"[a-z0-9][a-z0-9\\-]{0,61}[a-z0-9]?"}
          placeholder="For example, myfamily"
        />
      </label>
      <Button type="submit" disabled={isSubmittingSlug}>
        {#if isSubmittingSlug}
          <Loader2 class="inline h-4 w-4 animate-spin mr-1" />
        {/if}
        Continue
      </Button>
    </form>
  </div>
{:else if mode === "confirm"}
  <div class="flex flex-col items-center justify-center min-h-screen gap-4 p-6">
    <h1 class="text-2xl font-bold">Connect chat account</h1>
    {#if !context?.isAuthenticated}
      <p class="text-muted-foreground max-w-md text-center">
        Sign in to your Nocturne account to finish connecting your chat account.
      </p>
      <!-- eslint-disable svelte/no-navigation-without-resolve -- the sign-in address is a same-origin path -->
      <a
        href={signInUrl}
        class="px-6 py-2 bg-primary text-primary-foreground rounded-md hover:bg-primary/90"
      >
        Sign in
      </a>
      <!-- eslint-enable svelte/no-navigation-without-resolve -->
    {:else}
      <p class="text-muted-foreground max-w-md text-center">
        {#if pending?.platformUserName}
          Link the <strong>{platformName(pending.platform ?? "")}</strong>
          account
          <strong>@{pending.platformUserName}</strong>
          to your Nocturne account? It will be able to read your glucose and acknowledge your
          alerts.
        {:else}
          Allow the Nocturne bot to access glucose data on your behalf and send alerts to your
          <strong>{platformName(pending?.platform ?? "")}</strong>
          account?
        {/if}
      </p>
      <p class="text-muted-foreground max-w-md text-center text-sm">
        Only continue if you started this link yourself.
      </p>
      {#if claimError}
        <p class="text-destructive">{claimError}</p>
      {/if}
      {#if handedOff}
        <SignInGate reason="Sign in again to connect your chat account." />
      {:else}
        <Button onclick={handleClaim} disabled={isClaiming}>
          {#if isClaiming}
            <Loader2 class="inline h-4 w-4 animate-spin mr-1" />
          {/if}
          Connect
        </Button>
      {/if}
    {/if}
  </div>
{/if}
