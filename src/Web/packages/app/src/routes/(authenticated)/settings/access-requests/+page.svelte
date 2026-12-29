<script lang="ts">
  import { createMessageState } from "#lib/hooks/message-state.svelte.js";
  import MessageBanner from "#lib/forms/MessageBanner.svelte";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import UserPlus from "@lucide/svelte/icons/user-plus";
  import { getPendingRequests } from "#lib/api/generated/accessRequests.generated.remote.js";
  import AccessRequestCard from "./AccessRequestCard.svelte";

  const requestsQuery = getPendingRequests();
  const requests = $derived(requestsQuery.current ?? []);

  const message = createMessageState({ clearAfterMs: 3000 });
</script>

<svelte:head>
  <title>Access requests - Settings - Nocturne</title>
</svelte:head>

<div class="@container w-full py-6 space-y-6">
  <div class="flex items-center gap-3">
    <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <UserPlus class="h-6 w-6 text-primary" />
    </div>
    <div>
      <h1 class="text-2xl font-bold tracking-tight">Access requests</h1>
      <p class="text-muted-foreground">People who ask for access to a site on this server.</p>
    </div>
  </div>

  <MessageBanner message={message.current} />

  {#if requestsQuery.current === undefined && requestsQuery.error}
    <ReadFailed message="Could not load the access requests. Reload the page to try again." />
  {:else if requestsQuery.current === undefined}
    <ReadPending />
  {:else if requests.length === 0}
    <EmptyState
      art="people-group"
      variant="card"
      title="No pending access requests"
      body="When someone asks for access to a site, the request shows here."
    />
  {:else}
    <div class="space-y-4">
      {#each requests as request (request.subjectId)}
        <AccessRequestCard {request} {message} />
      {/each}
    </div>
  {/if}
</div>
