<script lang="ts">
  import { page } from "$app/state";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { canListRoles } from "#lib/authorization/roles.js";
  import { createMessageState } from "#lib/hooks/message-state.svelte.js";
  import MessageBanner from "#lib/forms/MessageBanner.svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import PermissionCategorySelector from "#lib/components/rbac/PermissionCategorySelector.svelte";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import CheckCircle2 from "@lucide/svelte/icons/circle-check";
  import XCircle from "@lucide/svelte/icons/circle-x";
  import Clock from "@lucide/svelte/icons/clock";
  import UserPlus from "@lucide/svelte/icons/user-plus";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import ChevronUp from "@lucide/svelte/icons/chevron-up";
  import {
    getPendingRequests,
    approve,
    deny,
  } from "#lib/api/generated/accessRequests.generated.remote.js";
  import { getRoles } from "#lib/api/generated/roles.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import RolesUnread from "#lib/components/members/RolesUnread.svelte";
  import RoleSummary from "#lib/components/members/RoleSummary.svelte";
  import { roleSummary } from "#lib/components/members/role-summary.svelte.js";
  import { relativeAge } from "#lib/utils/formatting.js";
  import FormError from "#lib/forms/FormError.svelte";

  // Queries
  const requestsQuery = getPendingRequests();
  const requests = $derived(requestsQuery.current ?? []);
  // The page is for a platform administrator, who may have no access to the members of this site.
  const rolesQuery = $derived(
    canListRoles(page.data.effectivePermissions ?? []) ? getRoles() : null
  );
  retainQuery(() => rolesQuery);
  const grantableRoles = $derived((rolesQuery?.current ?? []).filter((r) => r.canGrant));

  // Per-request role/permission selection
  let selectedRoleIds = $state<Record<string, string[]>>({});
  let selectedPermissions = $state<Record<string, string[]>>({});
  let showPermissions = $state<Record<string, boolean>>({});
  let limitTo24Hours = $state<Record<string, boolean>>({});

  function getRoleIds(subjectId: string): string[] {
    return selectedRoleIds[subjectId] ?? [];
  }

  function getPermissions(subjectId: string): string[] {
    return selectedPermissions[subjectId] ?? [];
  }

  function toggleRole(subjectId: string, roleId: string) {
    const current = getRoleIds(subjectId);
    if (current.includes(roleId)) {
      selectedRoleIds[subjectId] = current.filter((r) => r !== roleId);
    } else {
      selectedRoleIds[subjectId] = [...current, roleId];
    }
  }

  function setPermissions(subjectId: string, perms: string[]) {
    selectedPermissions[subjectId] = perms;
  }

  // Loading states
  let approvingId = $state<string | null>(null);
  let denyingId = $state<string | null>(null);
  let approveFailure = $state<{ subjectId: string; message: string } | null>(null);

  const message = createMessageState({ clearAfterMs: 3000 });

  async function handleApprove(subjectId: string) {
    approvingId = subjectId;
    approveFailure = null;
    try {
      const roleIds = getRoleIds(subjectId);
      const directPerms = getPermissions(subjectId);
      await approve({
        subjectId,
        request: {
          roleIds: roleIds.length > 0 ? roleIds : undefined,
          directPermissions: directPerms.length > 0 ? directPerms : undefined,
          limitTo24Hours: limitTo24Hours[subjectId] ?? false,
        },
      });
      message.success("Access request approved.", { wash: true });
    } catch (err) {
      approveFailure = {
        subjectId,
        message: describeSubmitError(err, "Failed to approve request. Try again."),
      };
    } finally {
      approvingId = null;
    }
  }

  async function handleDeny(subjectId: string) {
    denyingId = subjectId;
    message.clear();
    try {
      await deny(subjectId);
      message.success("Access request denied.", { wash: false });
    } catch (err) {
      message.error(describeSubmitError(err, "Failed to deny request. Try again."));
    } finally {
      denyingId = null;
    }
  }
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
      <p class="text-muted-foreground">Review and manage pending requests to access your data</p>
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
      body="When someone requests access to your data, they will appear here."
    />
  {:else}
    <div class="space-y-4">
      {#if !rolesQuery?.current && requests.some((r) => r.canApproveHere)}
        {#if rolesQuery}
          <RolesUnread query={rolesQuery} />
        {:else}
          <p class="text-sm text-muted-foreground">
            Your access to this site does not let you see its roles, so you cannot select one here.
          </p>
        {/if}
      {/if}
      {#each requests as request (request.subjectId)}
        {@const subjectId = request.subjectId!}
        <Card.Root>
          <Card.Header>
            <div class="flex items-start justify-between gap-4">
              <div class="space-y-1 flex-1 min-w-0">
                <Card.Title class="flex items-center gap-2">
                  <span class="truncate">
                    {request.name ?? "Unknown"}
                  </span>
                </Card.Title>
                {#if request.siteName}
                  <Card.Description>Site: {request.siteName}</Card.Description>
                {/if}
                {#if request.message}
                  <Card.Description>
                    {request.message}
                  </Card.Description>
                {/if}
              </div>
              <div class="flex items-center gap-1.5 text-xs text-muted-foreground shrink-0">
                <Clock class="h-3 w-3" />
                {relativeAge(request.createdAt, { fallback: "Unknown" })}
              </div>
            </div>
          </Card.Header>
          <Card.Content class="@container space-y-4">
            {#if request.canApproveHere}
              {#if rolesQuery?.current}
                <!-- Role multi-select -->
                <div class="space-y-2">
                  <Label>Roles</Label>
                  <div class="grid gap-2 @sm:grid-cols-2">
                    {#each grantableRoles as role (role.id)}
                      {@const summary = roleSummary(role)}
                      <div>
                        <div class="flex items-center gap-2">
                          <Checkbox
                            id="ar-role-{subjectId}-{role.id}"
                            checked={getRoleIds(subjectId).includes(role.id ?? "")}
                            aria-describedby={
                              summary ? `ar-role-summary-${subjectId}-${role.id}` : undefined
                            }
                            onCheckedChange={() => toggleRole(subjectId, role.id ?? "")}
                          />
                          <label
                            for="ar-role-{subjectId}-{role.id}"
                            class="text-sm text-foreground cursor-pointer select-none"
                          >
                            {role.name}
                          </label>
                        </div>
                        {#if summary}
                          <RoleSummary
                            {summary}
                            id="ar-role-summary-{subjectId}-{role.id}"
                            class="pl-6"
                          />
                        {/if}
                      </div>
                    {/each}
                  </div>
                </div>
              {/if}

              <!-- Direct permissions (collapsible) -->
              <Collapsible.Root
                open={showPermissions[subjectId] ?? false}
                onOpenChange={(open: boolean) => (showPermissions[subjectId] = open)}
              >
                <Collapsible.Trigger>
                  {#snippet child({ props }: { props: Record<string, unknown> })}
                    <Button {...props} variant="subtle" size="inline" class="w-full justify-start">
                      {#if showPermissions[subjectId]}
                        <ChevronUp class="h-4 w-4" />
                      {:else}
                        <ChevronDown class="h-4 w-4" />
                      {/if}
                      Direct permissions (optional)
                    </Button>
                  {/snippet}
                </Collapsible.Trigger>
                <Collapsible.Content>
                  <div class="mt-3">
                    <PermissionCategorySelector
                      bind:selected={
                        () => getPermissions(subjectId), (v) => setPermissions(subjectId, v)
                      }
                    />
                  </div>
                </Collapsible.Content>
              </Collapsible.Root>

              <!-- 24-hour limit -->
              <div class="flex items-start gap-2 rounded-md border p-3 bg-muted/30">
                <Checkbox
                  id="ar-24h-{subjectId}"
                  checked={limitTo24Hours[subjectId] ?? false}
                  onCheckedChange={(checked: boolean) => {
                    limitTo24Hours[subjectId] = checked === true;
                  }}
                />
                <div class="flex-1">
                  <label
                    for="ar-24h-{subjectId}"
                    class="text-sm font-medium cursor-pointer select-none"
                  >
                    Only last 24 hours
                  </label>
                  <p class="text-xs text-muted-foreground mt-0.5">
                    Restrict access to only the most recent 24 hours of data.
                  </p>
                </div>
              </div>
            {:else}
              <p class="text-sm text-muted-foreground">
                {#if request.siteName}
                  This request was made on a different site. To approve it, open that site.
                {:else}
                  Nocturne does not know the site of this request, so you cannot approve it. Deny
                  it, and tell the person to request access again.
                {/if}
              </p>
            {/if}

            <!-- Actions -->
            <FormError
              issues={approveFailure?.subjectId === subjectId ? approveFailure.message : null}
              focusOnShow
            />
            <div class="flex items-center gap-3">
              {#if request.canApproveHere}
                <Button
                  size="sm"
                  disabled={
                    approvingId === subjectId ||
                    (getRoleIds(subjectId).length === 0 && getPermissions(subjectId).length === 0)
                  }
                  onclick={() => handleApprove(subjectId)}
                >
                  {#if approvingId === subjectId}
                    <Loader2 class="mr-1.5 h-3.5 w-3.5 animate-spin" />
                  {:else}
                    <CheckCircle2 class="mr-1.5 h-3.5 w-3.5" />
                  {/if}
                  Approve
                </Button>
              {/if}

              <ConfirmDialog
                title="Deny access request"
                confirmLabel="Deny"
                onConfirm={() => handleDeny(subjectId)}
              >
                {#snippet trigger(props)}
                  <Button
                    {...props}
                    variant="outline-destructive"
                    size="sm"
                    disabled={denyingId === subjectId}
                  >
                    {#if denyingId === subjectId}
                      <Loader2 class="mr-1.5 h-3.5 w-3.5 animate-spin" />
                    {:else}
                      <XCircle class="mr-1.5 h-3.5 w-3.5" />
                    {/if}
                    Deny
                  </Button>
                {/snippet}
                {#snippet description()}
                  {#if request.name}
                    Deny the access request from {request.name}? They will not be granted access to
                    your data.
                  {:else}
                    Deny the access request from this user? They will not be granted access to your
                    data.
                  {/if}
                {/snippet}
              </ConfirmDialog>
            </div>
          </Card.Content>
        </Card.Root>
      {/each}
    </div>
  {/if}
</div>
