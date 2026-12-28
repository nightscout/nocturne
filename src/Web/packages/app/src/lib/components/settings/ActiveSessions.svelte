<script lang="ts">
  import { createMessageState } from "#lib/hooks/message-state.svelte.js";
  import MessageBanner from "#lib/forms/MessageBanner.svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import Monitor from "@lucide/svelte/icons/monitor";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Clock from "@lucide/svelte/icons/clock";
  import LoaderCircle from "@lucide/svelte/icons/loader-circle";
  import LogOut from "@lucide/svelte/icons/log-out";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";
  import { list, revoke, revokeOthers } from "#lib/api/generated/sessions.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { plural } from "#lib/utils/plural.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";

  type SessionInfo = {
    sessionId?: string;
    deviceDescription?: string | null;
    ipAddress?: string | null;
    lastActiveAt?: string | Date;
    expiresAt?: string | Date;
    isCurrent?: boolean;
  };

  // Remote queries
  const sessionsQuery = list();
  const sessions = $derived<SessionInfo[]>(sessionsQuery.current ?? []);
  const otherSessionCount = $derived(sessions.filter((s) => !s.isCurrent).length);

  // A session opened from a sign-in link ends itself only.
  const handedOff = $derived(isHandedOffSession());

  // Loading/error states
  let logoutForm = $state<HTMLFormElement | undefined>(undefined);
  let isRevoking = $state<string | null>(null);
  let isRevokingOthers = $state(false);

  const message = createMessageState({ clearAfterMs: 3000 });

  const MOBILE_DEVICES = ["iphone", "ipad", "android", "phone", "mobile"];

  function isMobileDevice(description: string | null | undefined): boolean {
    if (!description) return false;
    const lower = description.toLowerCase();
    return MOBILE_DEVICES.some((d) => lower.includes(d));
  }

  /** Handle revoking a session */
  async function handleRevoke(sessionId: string, isCurrent: boolean) {
    isRevoking = sessionId;
    message.clear();
    try {
      await revoke(sessionId);
      if (isCurrent) {
        // Revoking the current session is a logout — submit the POST-only
        // logout endpoint so the session cookies are cleared too.
        logoutForm?.requestSubmit();
        return;
      }
      message.success("Session signed out.", { wash: false });
    } catch (err) {
      message.error(describeSubmitError(err, "Failed to sign out the session. Try again."));
    } finally {
      isRevoking = null;
    }
  }

  /** Handle signing out everywhere else */
  async function handleRevokeOthers() {
    isRevokingOthers = true;
    message.clear();
    try {
      await revokeOthers();
      message.success("All other sessions signed out.", { wash: false });
    } catch (err) {
      message.error(describeSubmitError(err, "Failed to sign out other sessions. Try again."));
    } finally {
      isRevokingOthers = false;
    }
  }
</script>

<!-- Revoking this device's session finishes as a logout; POST so the endpoint
     stays unreachable by cross-site GET. -->
<form method="POST" action="/auth/logout" bind:this={logoutForm} hidden></form>

<div class="space-y-4">
  <div class="flex flex-wrap items-start justify-between gap-3">
    <div class="space-y-1">
      <h2 class="text-lg font-semibold tracking-tight">Sessions</h2>
      <p class="text-sm text-muted-foreground">Devices currently signed in to your account</p>
    </div>
    {#if otherSessionCount > 0 && !handedOff}
      <ConfirmDialog
        title="Sign out everywhere else"
        confirmLabel="Sign out"
        onConfirm={handleRevokeOthers}
      >
        {#snippet trigger(props)}
          <Button
            {...props}
            type="button"
            variant="outline"
            size="sm"
            class="shrink-0"
            disabled={isRevokingOthers}
          >
            {#if isRevokingOthers}
              <LoaderCircle class="mr-1.5 h-3.5 w-3.5 animate-spin" />
            {:else}
              <LogOut class="mr-1.5 h-3.5 w-3.5" />
            {/if}
            Sign out everywhere else
          </Button>
        {/snippet}
        {#snippet description()}
          {plural(otherSessionCount, ["Sign out # other session?", "Sign out # other sessions?"])}
          This device stays signed in. The other devices will need to sign in again, and Nocturne
          stops trusting them.
        {/snippet}
      </ConfirmDialog>
    {/if}
  </div>

  <MessageBanner message={message.current} />

  {#if handedOff && otherSessionCount > 0}
    <SignInGate reason="Sign in again to sign out your other sessions." />
  {/if}

  {#if sessionsQuery.current === undefined && sessionsQuery.error}
    <ReadFailed message="Could not load the sessions. Reload the page to try again." />
  {:else if sessionsQuery.current === undefined}
    <ReadPending />
  {:else if sessions.length === 0}
    <EmptyState art="phone" variant="card" title="No active sessions found" />
  {:else}
    {#each sessions as session (session.sessionId)}
      <Card.Root>
        <Card.Header>
          <div class="flex items-start justify-between gap-4">
            <div class="flex items-start gap-3 flex-1 min-w-0">
              <div
                class="mt-0.5 flex h-9 w-9 shrink-0 items-center justify-center rounded-lg bg-muted"
              >
                {#if isMobileDevice(session.deviceDescription)}
                  <Smartphone class="h-4.5 w-4.5 text-muted-foreground" />
                {:else}
                  <Monitor class="h-4.5 w-4.5 text-muted-foreground" />
                {/if}
              </div>
              <div class="space-y-1 min-w-0">
                <Card.Title class="flex items-center gap-2 flex-wrap">
                  <span class="truncate">
                    {session.deviceDescription ?? "Unknown device"}
                  </span>
                  {#if session.isCurrent}
                    <Badge variant="secondary" class="shrink-0">This device</Badge>
                  {/if}
                </Card.Title>
                <Card.Description>
                  <span class="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
                    <span class="flex items-center gap-1.5">
                      <Clock class="h-3 w-3" />
                      Last active {formatMediumDateTime(session.lastActiveAt)}
                    </span>
                    {#if session.ipAddress}
                      <span>IP {session.ipAddress}</span>
                    {/if}
                  </span>
                </Card.Description>
              </div>
            </div>
            {#if session.isCurrent || !handedOff}
              <ConfirmDialog
                title={session.isCurrent ? "Sign out this device" : "Sign out session"}
                confirmLabel="Sign out"
                onConfirm={() => handleRevoke(session.sessionId!, session.isCurrent ?? false)}
              >
                {#snippet trigger(props)}
                  <Button
                    {...props}
                    type="button"
                    variant="outline-destructive"
                    size="sm"
                    class="shrink-0"
                    disabled={isRevoking === session.sessionId}
                  >
                    {#if isRevoking === session.sessionId}
                      <LoaderCircle class="mr-1.5 h-3.5 w-3.5 animate-spin" />
                    {:else}
                      <Trash2 class="mr-1.5 h-3.5 w-3.5" />
                    {/if}
                    Sign out
                  </Button>
                {/snippet}
                {#snippet description()}
                  {#if session.isCurrent}
                    This is the session you are using now. Signing it out logs you out here.
                  {:else if session.deviceDescription}
                    Sign out {session.deviceDescription}? It will need to sign in again.
                  {:else}
                    Sign out this device? It will need to sign in again.
                  {/if}
                {/snippet}
              </ConfirmDialog>
            {/if}
          </div>
        </Card.Header>
      </Card.Root>
    {/each}
  {/if}
</div>
