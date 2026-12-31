<script lang="ts">
  import type { createMessageState } from "#lib/hooks/message-state.svelte.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import RoleSummary from "#lib/components/members/RoleSummary.svelte";
  import { roleSummary } from "#lib/components/members/role-summary.svelte.js";
  import PermissionCategorySelector from "#lib/components/rbac/PermissionCategorySelector.svelte";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import CheckCircle2 from "@lucide/svelte/icons/circle-check";
  import XCircle from "@lucide/svelte/icons/circle-x";
  import Clock from "@lucide/svelte/icons/clock";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import ChevronUp from "@lucide/svelte/icons/chevron-up";
  import type { AccessRequestDto } from "#lib/api/index.js";
  import {
    approve,
    deny,
    getGrantOptions,
  } from "#lib/api/generated/accessRequests.generated.remote.js";
  import { getAll as getSites } from "#lib/api/generated/tenants.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { relativeAge } from "#lib/utils/formatting.js";
  import FormError from "#lib/forms/FormError.svelte";

  let {
    request,
    message,
  }: { request: AccessRequestDto; message: ReturnType<typeof createMessageState> } = $props();

  const subjectId = $derived(request.subjectId!);

  // Only a request with no site asks for one, so every other request reads no list of sites.
  const sitesQuery = $derived(request.siteId ? undefined : getSites());
  let chosenSiteId = $state<string>();
  const chosenSite = $derived(sitesQuery?.current?.find((site) => site.id === chosenSiteId));

  const optionsQuery = $derived(
    request.siteId || chosenSiteId
      ? getGrantOptions({ subjectId, tenantId: request.siteId ? undefined : chosenSiteId })
      : undefined
  );
  const options = $derived(optionsQuery?.current);
  const grantableRoles = $derived((options?.roles ?? []).filter((role) => role.canGrant));

  let roleIds = $state<string[]>([]);
  let permissions = $state<string[]>([]);
  let showPermissions = $state(false);
  let limitTo24Hours = $state(false);

  function chooseSite(siteId: string) {
    chosenSiteId = siteId;
    // Roles belong to a site, and what may be given differs with it.
    roleIds = [];
    permissions = [];
  }

  function toggleRole(roleId: string) {
    roleIds = roleIds.includes(roleId)
      ? roleIds.filter((id) => id !== roleId)
      : [...roleIds, roleId];
  }

  let approving = $state(false);
  let denying = $state(false);
  let approveFailure = $state<string | null>(null);

  async function handleApprove() {
    approving = true;
    approveFailure = null;
    try {
      await approve({
        subjectId,
        request: {
          roleIds: roleIds.length > 0 ? roleIds : undefined,
          directPermissions: permissions.length > 0 ? permissions : undefined,
          limitTo24Hours,
          tenantId: request.siteId ? undefined : chosenSiteId,
        },
      });
      message.success("Access request approved.", { wash: true });
    } catch (err) {
      approveFailure = describeSubmitError(err, "Failed to approve request. Try again.");
    } finally {
      approving = false;
    }
  }

  async function handleDeny() {
    denying = true;
    message.clear();
    try {
      await deny(subjectId);
      message.success("Access request denied.", { wash: false });
    } catch (err) {
      message.error(describeSubmitError(err, "Failed to deny request. Try again."));
    } finally {
      denying = false;
    }
  }
</script>

<Card.Root>
  <Card.Header>
    <div class="flex items-start justify-between gap-4">
      <div class="space-y-1 flex-1 min-w-0">
        <Card.Title class="flex items-center gap-2">
          <span class="truncate">{request.name ?? "Unknown"}</span>
        </Card.Title>
        {#if request.siteId}
          <Card.Description>
            Request for the site {request.siteName} ({request.siteSlug})
          </Card.Description>
        {/if}
        {#if request.message}
          <Card.Description>{request.message}</Card.Description>
        {/if}
      </div>
      <div class="flex items-center gap-1.5 text-xs text-muted-foreground shrink-0">
        <Clock class="h-3 w-3" />
        {relativeAge(request.createdAt, { fallback: "Unknown" })}
      </div>
    </div>
  </Card.Header>
  <Card.Content class="@container space-y-4">
    {#if !request.siteId}
      <div class="space-y-2">
        <p class="text-sm text-muted-foreground">
          Nocturne does not know the site of this request, or the site is gone. Select the site that
          the person gets access to.
        </p>
        <Label for="ar-site-{subjectId}">Site</Label>
        {#if sitesQuery?.error}
          <ReadFailed message="Could not load the sites. Reload the page to try again." />
        {:else}
          <Select.Root type="single" value={chosenSiteId ?? ""} onValueChange={chooseSite}>
            <Select.Trigger id="ar-site-{subjectId}" class="w-full">
              {chosenSite?.displayName ?? "Select a site"}
            </Select.Trigger>
            <Select.Content>
              {#each sitesQuery?.current ?? [] as site (site.id)}
                <Select.Item value={site.id ?? ""} label={site.displayName}>
                  {site.displayName} ({site.slug})
                </Select.Item>
              {/each}
            </Select.Content>
          </Select.Root>
        {/if}
      </div>
    {/if}

    {#if optionsQuery?.error}
      <ReadFailed message="Could not load the roles of the site. Reload the page to try again." />
    {:else if optionsQuery && !options}
      <ReadPending />
    {:else if options}
      {#if options.dataOnly}
        <p class="text-sm text-muted-foreground">
          You do not have your own access to this site, so you can give access to its data only. For
          a role that manages the site, an owner must approve the request on the site.
        </p>
      {/if}

      {#if grantableRoles.length > 0}
        <div class="space-y-2">
          <Label>Roles</Label>
          <div class="grid gap-2 @sm:grid-cols-2">
            {#each grantableRoles as role (role.id)}
              {@const summary = roleSummary(role)}
              <div>
                <div class="flex items-center gap-2">
                  <Checkbox
                    id="ar-role-{subjectId}-{role.id}"
                    checked={roleIds.includes(role.id ?? "")}
                    aria-describedby={
                      summary ? `ar-role-summary-${subjectId}-${role.id}` : undefined
                    }
                    onCheckedChange={() => toggleRole(role.id ?? "")}
                  />
                  <label
                    for="ar-role-{subjectId}-{role.id}"
                    class="text-sm text-foreground cursor-pointer select-none"
                  >
                    {role.name}
                  </label>
                </div>
                {#if summary}
                  <RoleSummary {summary} id="ar-role-summary-{subjectId}-{role.id}" class="pl-6" />
                {/if}
              </div>
            {/each}
          </div>
        </div>
      {/if}

      <Collapsible.Root bind:open={showPermissions}>
        <Collapsible.Trigger>
          {#snippet child({ props }: { props: Record<string, unknown> })}
            <Button {...props} variant="subtle" size="inline" class="w-full justify-start">
              {#if showPermissions}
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
              bind:selected={permissions}
              lockedAtoms={options.refusedPermissions}
            />
          </div>
        </Collapsible.Content>
      </Collapsible.Root>

      <div class="flex items-start gap-2 rounded-md border p-3 bg-muted/30">
        <Checkbox
          id="ar-24h-{subjectId}"
          checked={limitTo24Hours || options.limitedTo24Hours}
          disabled={options.limitedTo24Hours}
          onCheckedChange={(checked: boolean) => (limitTo24Hours = checked === true)}
        />
        <div class="flex-1">
          <label for="ar-24h-{subjectId}" class="text-sm font-medium cursor-pointer select-none">
            Only last 24 hours
          </label>
          <p class="text-xs text-muted-foreground mt-0.5">
            {#if options.limitedTo24Hours}
              You can see the last 24 hours only, so you cannot give more history than that.
            {:else}
              Restrict access to only the most recent 24 hours of data.
            {/if}
          </p>
        </div>
      </div>
    {/if}

    <!-- Actions -->
    <FormError issues={approveFailure} focusOnShow />
    <div class="flex items-center gap-3">
      <Button
        size="sm"
        disabled={approving || !options || (roleIds.length === 0 && permissions.length === 0)}
        onclick={handleApprove}
      >
        {#if approving}
          <Loader2 class="mr-1.5 h-3.5 w-3.5 animate-spin" />
        {:else}
          <CheckCircle2 class="mr-1.5 h-3.5 w-3.5" />
        {/if}
        Approve
      </Button>

      <ConfirmDialog title="Deny access request" confirmLabel="Deny" onConfirm={handleDeny}>
        {#snippet trigger(props)}
          <Button {...props} variant="outline-destructive" size="sm" disabled={denying}>
            {#if denying}
              <Loader2 class="mr-1.5 h-3.5 w-3.5 animate-spin" />
            {:else}
              <XCircle class="mr-1.5 h-3.5 w-3.5" />
            {/if}
            Deny
          </Button>
        {/snippet}
        {#snippet description()}
          {#if request.name}
            Deny the access request from {request.name}? They do not get access to the site, and
            Nocturne deletes their account.
          {:else}
            Deny this access request? The person does not get access to the site, and Nocturne
            deletes their account.
          {/if}
        {/snippet}
      </ConfirmDialog>
    </div>
  </Card.Content>
</Card.Root>
