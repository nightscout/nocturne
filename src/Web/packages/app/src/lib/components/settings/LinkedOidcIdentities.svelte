<script lang="ts">
  import { createMessageState } from "#lib/hooks/message-state.svelte.js";
  import MessageBanner from "#lib/forms/MessageBanner.svelte";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { invalidateAll } from "$app/navigation";
  import Link2 from "@lucide/svelte/icons/link-2";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Clock from "@lucide/svelte/icons/clock";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import { fingerprintArtwork } from "#lib/watercolour-icons.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";
  import {
    getLinkedIdentities,
    unlinkIdentity,
  } from "#lib/api/generated/oidcs.generated.remote.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import ProviderAccountName from "#lib/components/auth/ProviderAccountName.svelte";
  import { isRecord } from "#lib/utils/type-guards.js";
  import { getProvidersInfo } from "#routes/(unauthenticated)/auth/auth.remote.js";
  import { choiceKey, choiceLinkAddress } from "#lib/components/auth/provider-choice.js";
  import { hardNavigate } from "#lib/navigation/hard-navigate.js";

  interface Props {
    primaryAuthFactorCount: number;
    /** The identity a recovery just linked, marked in the list. */
    justAddedId?: string;
    /** List only: the session cannot add or remove a sign-in method, so neither control shows. */
    readOnly?: boolean;
  }

  const { primaryAuthFactorCount, justAddedId, readOnly = false }: Props = $props();

  const linkedQuery = getLinkedIdentities();
  const providersQuery = getProvidersInfo();

  const identities = $derived(linkedQuery.current?.identities ?? []);
  const relayNeedsPasskey = $derived(linkedQuery.current?.relayNeedsPasskey ?? false);

  let showRemoveDialog = $state(false);
  let removeTarget = $state<{
    id?: string;
    providerName?: string;
    isNocturneRelay?: boolean;
    loginName?: string | null;
    email?: string | null;
  } | null>(null);
  let isRemoving = $state<string | null>(null);

  let showPickerDialog = $state(false);

  const canRemove = $derived(primaryAuthFactorCount > 1);

  /**
   * The choices already linked, by `choiceKey`. A relay link that needs linking again is left out,
   * so its upstream is offered again.
   */
  const linkedChoices = $derived(
    new Set(
      identities
        .filter((i) => !i.needsRelink)
        .map((i) =>
          choiceKey({
            id: i.providerId,
            upstream: i.isNocturneRelay ? i.upstreamProvider : undefined,
          })
        )
    )
  );

  /**
   * A person links one account of each provider, so a linked choice is not offered again. Nocturne
   * Relay is one choice for each upstream provider it offers, so linking one leaves the others;
   * while it lists none, it is one choice that leads to its own chooser and stays offered.
   */
  const availableProviders = $derived(
    (providersQuery.current?.providers ?? []).filter(
      (p) => p.id && ((p.isNocturneRelay && !p.upstream) || !linkedChoices.has(choiceKey(p)))
    )
  );
  const offersRelay = $derived(availableProviders.some((p) => p.isNocturneRelay));
  /**
   * In its grace period the relay signs in only accounts this server already knows, so it links
   * none.
   */
  const relayInGrace = $derived(
    availableProviders.some((p) => p.isNocturneRelay && p.admitsOnlyKnownAccounts)
  );
  const relayLinkBlocked = $derived(offersRelay && (relayInGrace || relayNeedsPasskey));
  const relayBlockedNoteId = $props.id();

  const removeTargetAccount = $derived(removeTarget?.loginName ?? removeTarget?.email);

  /** A linked sign-in's name: two can share a provider name when one goes through Nocturne Relay. */
  function methodName(identity: { providerName?: string; isNocturneRelay?: boolean }): string {
    const name = identity.providerName ?? "Unknown provider";
    return identity.isNocturneRelay ? `${name} via Nocturne Relay` : name;
  }

  const message = createMessageState({ clearAfterMs: 5000 });

  function confirmRemove(identity: NonNullable<typeof removeTarget>) {
    removeTarget = identity;
    showRemoveDialog = true;
  }

  function errorBodyCode(err: unknown): unknown {
    return isRecord(err) && isRecord(err.body) ? err.body.error : undefined;
  }

  async function handleRemove() {
    if (!removeTarget?.id) return;
    isRemoving = removeTarget.id;
    message.clear();
    showRemoveDialog = false;

    try {
      await unlinkIdentity(removeTarget.id);
      await invalidateAll();
      message.success("Sign-in method removed.", { wash: false });
    } catch (err) {
      confirmIdentity.askAfterRefusal(err);
      if (errorBodyCode(err) === "owner_passkey_required") {
        message.error("You own a site. Add a passkey before you remove this sign-in method.");
      } else if (errorStatus(err) === 409 || errorBodyCode(err) === "last_factor") {
        message.error("Cannot remove your only sign-in method. Add another first.");
      } else {
        message.error(describeSubmitError(err, "Failed to remove sign-in method."));
      }
    } finally {
      isRemoving = null;
      removeTarget = null;
    }
  }

  function openPicker() {
    showPickerDialog = true;
  }

  function pickProvider(provider: { id?: string; upstream?: string }) {
    if (!provider.id) return;
    showPickerDialog = false;
    hardNavigate(choiceLinkAddress(provider, "/settings/account"));
  }
</script>

<Card.Root>
  <Card.Header>
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <Card.Title class="flex items-center gap-2">
          <Link2 class="h-5 w-5" />
          Linked sign-in methods
        </Card.Title>
        <Card.Description>
          Sign in to Nocturne with an external identity provider such as Google, Microsoft, or
          GitHub.
        </Card.Description>
      </div>
      {#if !readOnly}
        <Button
          variant="outline"
          size="sm"
          disabled={availableProviders.length === 0}
          onclick={openPicker}
        >
          <Plus class="mr-1.5 h-3.5 w-3.5" />
          Link an account
        </Button>
      {/if}
    </div>
  </Card.Header>
  <Card.Content class="space-y-3">
    <MessageBanner message={message.current} />

    {#if linkedQuery.current === undefined && linkedQuery.error}
      <ReadFailed
        compact
        message="Could not load the linked sign-in methods. Reload the page to try again."
      />
    {:else if linkedQuery.current === undefined}
      <ReadPending />
    {:else if identities.length === 0}
      <EmptyState
        art={fingerprintArtwork}
        title="No linked sign-in methods"
        body="Add one to sign in with an external provider."
      />
    {:else}
      {#each identities as identity (identity.id)}
        <div class="flex items-center justify-between gap-4 rounded-md border p-3">
          <div class="space-y-1 flex-1 min-w-0">
            <p class="flex flex-wrap items-center gap-2 text-sm font-medium">
              {identity.providerName ?? "Unknown provider"}
              {#if identity.isNocturneRelay}
                <span class="text-xs font-normal text-muted-foreground">via Nocturne Relay</span>
              {/if}
              {#if identity.id === justAddedId}
                <Badge variant="secondary" size="sm">Added just now</Badge>
              {/if}
              {#if identity.needsRelink}
                <Badge variant="outline" size="sm">Link again</Badge>
              {/if}
            </p>
            {#if identity.loginName}
              <p class="text-sm" data-testid="linked-login-name">
                <ProviderAccountName name={identity.loginName} />
              </p>
            {:else if identity.displayName}
              <p class="text-sm" data-testid="linked-display-name">
                Name: <ProviderAccountName name={identity.displayName} />
              </p>
            {/if}
            {#if identity.needsRelink}
              <p class="text-xs text-muted-foreground">
                This link stopped working when this server connected to Nocturne Relay again. Link
                Nocturne Relay again to sign in with it.
              </p>
            {/if}
            {#if identity.keptForOwnerSignIn && !readOnly}
              <p class="text-xs text-muted-foreground">
                You own a site. Without this sign-in method, you can sign in only through Nocturne
                Relay. Add a passkey before you remove it.
              </p>
            {/if}
            {#if identity.email}
              <p class="text-xs text-muted-foreground truncate">
                {identity.email}
              </p>
            {/if}
            <div class="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
              {#if identity.linkedAt}
                <span class="flex items-center gap-1">
                  <Clock class="h-3 w-3" />
                  Linked {formatMediumDateTime(identity.linkedAt)}
                </span>
              {/if}
              {#if identity.lastUsedAt}
                <span class="flex items-center gap-1">
                  <Clock class="h-3 w-3" />
                  Last used {formatMediumDateTime(identity.lastUsedAt)}
                </span>
              {/if}
            </div>
          </div>
          {#if !readOnly}
            <Button
              type="button"
              variant="ghost-destructive"
              size="icon-sm"
              class="shrink-0"
              aria-label={`Remove ${methodName(identity)}`}
              disabled={!canRemove || identity.keptForOwnerSignIn || isRemoving === identity.id}
              title={
                !canRemove
                  ? "This is your only sign-in method."
                  : identity.keptForOwnerSignIn
                    ? "Add a passkey before you remove this sign-in method."
                    : undefined
              }
              onclick={() => confirmRemove(identity)}
            >
              {#if isRemoving === identity.id}
                <Loader2 class="h-3.5 w-3.5 animate-spin" />
              {:else}
                <Trash2 class="h-3.5 w-3.5" />
              {/if}
            </Button>
          {/if}
        </div>
      {/each}
    {/if}

    {#if !readOnly && !canRemove && identities.length > 0}
      <p class="text-xs text-muted-foreground">
        You cannot remove your only sign-in method. Add another first.
      </p>
    {/if}

    {#if availableProviders.length === 0 && identities.length > 0}
      <p class="text-xs text-muted-foreground">All available providers are already linked.</p>
    {/if}
  </Card.Content>
</Card.Root>

<!-- Remove confirmation dialog -->
<Dialog.Root bind:open={showRemoveDialog}>
  <Dialog.Content>
    <Dialog.Header>
      <Dialog.Title>Remove sign-in method</Dialog.Title>
      <Dialog.Description>
        {#if removeTarget && removeTargetAccount}
          Are you sure you want to remove the {methodName(removeTarget)} sign-in method for
          <ProviderAccountName name={removeTargetAccount} />?
        {:else if removeTarget}
          Are you sure you want to remove the {methodName(removeTarget)} sign-in method?
        {:else}
          Are you sure you want to remove the linked sign-in method?
        {/if}
        You will no longer be able to sign in with this sign-in method.
      </Dialog.Description>
    </Dialog.Header>
    <Dialog.Footer>
      <Button variant="outline" onclick={() => (showRemoveDialog = false)}>Cancel</Button>
      <Button variant="destructive" onclick={handleRemove}>Remove</Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>

<!-- Provider picker dialog -->
<Dialog.Root bind:open={showPickerDialog}>
  <Dialog.Content>
    <Dialog.Header>
      <Dialog.Title>Link a sign-in method</Dialog.Title>
      <Dialog.Description>
        Choose an identity provider to link to your Nocturne account.
      </Dialog.Description>
    </Dialog.Header>
    <div class="space-y-2 py-4">
      {#if availableProviders.length === 0}
        <EmptyState
          art={fingerprintArtwork}
          size="compact"
          title="No providers available to link"
        />
      {:else}
        {#each availableProviders as provider (choiceKey(provider))}
          <Button
            variant="outline"
            class="w-full justify-start"
            disabled={provider.isNocturneRelay && relayLinkBlocked}
            aria-describedby={
              provider.isNocturneRelay && relayLinkBlocked ? relayBlockedNoteId : undefined
            }
            onclick={() => pickProvider(provider)}
          >
            <Link2 class="mr-2 h-4 w-4" />
            {provider.name ?? provider.id}
            {#if provider.isNocturneRelay && provider.upstream}
              <span class="ml-auto text-xs font-normal text-muted-foreground">
                via Nocturne Relay
              </span>
            {/if}
          </Button>
        {/each}
        {#if relayLinkBlocked}
          <p id={relayBlockedNoteId} class="text-xs text-muted-foreground">
            {#if relayInGrace}
              The Nocturne Relay plan of this server is in its grace period. You cannot link a
              sign-in through Nocturne Relay until the plan is paid.
            {:else}
              You own a site. Add a passkey before you link a sign-in through Nocturne Relay.
            {/if}
          </p>
        {/if}
      {/if}
    </div>
    <Dialog.Footer>
      <Button variant="outline" onclick={() => (showPickerDialog = false)}>Cancel</Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
