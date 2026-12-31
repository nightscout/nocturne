<script lang="ts" module>
  export interface MemberChanges {
    roleIds?: string[];
    /** The roles the editor opened with, so that the save changes only what the person changed. */
    seenRoleIds?: string[];
    permissions?: string[];
    /** As `seenRoleIds`, for `permissions`. */
    seenPermissions?: string[];
    limitTo24Hours?: boolean;
    /** The new end instant, or null to remove the end. */
    accessEndsAt?: string | null;
  }
</script>

<script lang="ts">
  import { resolve } from "$app/paths";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import PermissionCategorySelector from "#lib/components/rbac/PermissionCategorySelector.svelte";
  import PermissionSummary from "#lib/components/rbac/PermissionSummary.svelte";
  import UserAvatar from "#lib/components/account/UserAvatar.svelte";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import CalendarClock from "@lucide/svelte/icons/calendar-clock";
  import CalendarX from "@lucide/svelte/icons/calendar-x";
  import Clock from "@lucide/svelte/icons/clock";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Settings2 from "@lucide/svelte/icons/settings-2";
  import History from "@lucide/svelte/icons/history";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import ChevronUp from "@lucide/svelte/icons/chevron-up";
  import KeyRound from "@lucide/svelte/icons/key-round";
  import Users from "@lucide/svelte/icons/users";
  import { formatList, formatMediumDateTime, formatShortDate } from "#lib/utils/formatting.js";
  import RolesUnread, { type RolesQuery } from "#lib/components/members/RolesUnread.svelte";
  import RoleSummary from "#lib/components/members/RoleSummary.svelte";
  import { roleSummary } from "#lib/components/members/role-summary.svelte.js";
  import AccessEndField from "#lib/components/members/AccessEndField.svelte";
  import {
    accessEndDate,
    accessEndDay,
    accessEndInstant,
    isAccessEndChoiceValid,
  } from "#lib/components/members/access-end.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import FormError from "#lib/forms/FormError.svelte";
  import {
    MemberAboveCaller,
    MemberReasonKind,
    type TenantMemberDto,
    type TenantRoleDto,
  } from "@nocturne/api-client";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    member: TenantMemberDto;
    /** Undefined until they are read. */
    roles: TenantRoleDto[] | undefined;
    rolesQuery?: RolesQuery | null;
    canEditRoles: boolean;
    canManage: boolean;
    canViewHistory?: boolean;
    /**
     * The viewer holds members.manage, the only one the API tells who has no confirmed recovery
     * email.
     */
    canSeeRecoveryEmail?: boolean;
    isExpanded: boolean;
    isSaving: boolean;
    isRemoving?: boolean;
    /** Why the last save or removal of this member was refused. */
    problem?: string | null;
    currentSubjectId?: string;
    /** When the caller's own access ends. The member's end cannot pass it or be removed. */
    callerAccessEndsAt?: string;
    onToggleExpand: () => void;
    onSave: (changes: MemberChanges) => void;
    onRemove: () => void;
  }

  let {
    member,
    roles,
    rolesQuery,
    canEditRoles = false,
    canManage = false,
    canViewHistory = false,
    canSeeRecoveryEmail = false,
    isExpanded = false,
    isSaving = false,
    isRemoving = false,
    problem = null,
    currentSubjectId,
    callerAccessEndsAt,
    onToggleExpand,
    onSave,
    onRemove,
  }: Props = $props();

  let removalOpen = $state(false);
  /** The last thing the person asked for here is the removal, not a save, so `problem` is of that. */
  let removalAsked = $state(false);
  /** The dialog says the reason while it is open, and the card does after that. */
  const dialogSaysProblem = $derived(removalOpen && removalAsked);

  const historyLabel = $derived(
    member.name ? `View history for ${member.name}` : "View history for this member"
  );

  /**
   * The server refuses role and permission changes and removal on the caller's own membership, so
   * neither the editor nor the remove action is offered on your own row.
   */
  const isSelf = $derived(!!currentSubjectId && member.subjectId === currentSubjectId);

  /**
   * The API says the caller may not change this member, because the member's access outlasts the
   * caller's.
   */
  const outlastsCaller = $derived(member.outlastsCaller === true);
  const outlastsReasonId = $derived(`member-outlasts-${member.subjectId}`);

  /** The member holds no direct reason, so the API refuses every change and removal on this site. */
  const accessFromTeamOnly = $derived(member.hasDirect === false);
  const fromTeamReasonId = $derived(`member-from-team-${member.subjectId}`);
  const canEdit = $derived(canEditRoles && !accessFromTeamOnly);
  const showsFromTeamReason = $derived(accessFromTeamOnly && (canEditRoles || canManage));

  /**
   * The API says the member holds more than the caller could give, so it refuses their removal and
   * a change of their end date or 24-hour limit. Roles and direct permissions are still edited one
   * by one, unless what is above the caller is the member's history: then the API refuses those
   * too.
   */
  const readsMoreHistory = $derived(member.aboveCaller === MemberAboveCaller.History);
  const viewOnly = $derived(outlastsCaller || readsMoreHistory);
  const showsAboveReason = $derived(
    !!member.aboveCaller && canManage && !isSelf && !outlastsCaller && !accessFromTeamOnly
  );
  const aboveReasonId = $derived(`member-above-${member.subjectId}`);

  const describedBy = $derived(
    [
      outlastsCaller ? outlastsReasonId : null,
      showsFromTeamReason ? fromTeamReasonId : null,
      showsAboveReason ? aboveReasonId : null,
    ]
      .filter(Boolean)
      .join(" ") || undefined
  );

  const teamReasons = $derived(
    (member.reasons ?? []).filter((r) => r.kind === MemberReasonKind.Team)
  );

  /**
   * Only the direct reason is edited, so a member who also holds a team's reason starts the editor
   * from it.
   */
  const edited = $derived(
    (teamReasons.length > 0 && member.reasons?.find((r) => r.kind === MemberReasonKind.Direct)) ||
      member
  );

  let editingRoleIds = $state<string[]>([]);
  let editingPermissions = $state<string[]>([]);
  let originalRoleIds = $state<string[]>([]);
  let originalPermissions = $state<string[]>([]);
  let editingLimitTo24Hours = $state(false);
  let originalLimitTo24Hours = $state(false);
  let showDirectPermissions = $state(false);
  let editingEndDay = $state("");
  let originalEndDay = $state("");

  const grantableRoles = $derived((roles ?? []).filter((r) => r.canGrant));

  /** The server keeps a held role the editor cannot grant as is, so it shows read-only. */
  const ungrantableHeldRoles = $derived(
    (edited.roles ?? []).filter((held) => !grantableRoles.some((r) => r.id === held.roleId))
  );

  /** Union of all permissions from the currently selected roles */
  const rolePermissions = $derived(
    editingRoleIds.flatMap((rid) => {
      const role =
        grantableRoles.find((r) => r.id === rid) ??
        ungrantableHeldRoles.find((r) => r.roleId === rid);
      return role?.permissions ?? [];
    })
  );

  const areRolesDirty = $derived(
    JSON.stringify([...editingRoleIds].sort()) !== JSON.stringify([...originalRoleIds].sort())
  );
  const arePermissionsDirty = $derived(
    JSON.stringify([...editingPermissions].sort()) !==
      JSON.stringify([...originalPermissions].sort())
  );
  const isLimitDirty = $derived(editingLimitTo24Hours !== originalLimitTo24Hours);
  const isEndDirty = $derived(editingEndDay !== originalEndDay);
  const isDirty = $derived(areRolesDirty || arePermissionsDirty || isLimitDirty || isEndDirty);

  function isOwnerRole(roleId: string | undefined): boolean {
    return (
      roles?.find((r) => r.id === roleId)?.slug === "owner" ||
      (edited.roles ?? []).some((r) => r.roleId === roleId && r.slug === "owner")
    );
  }

  const editingOwner = $derived(editingRoleIds.some(isOwnerRole));
  const now = new Now(60_000);
  const endOffered = $derived(
    !isEndDirty ||
      isAccessEndChoiceValid(
        editingEndDay,
        { now: now.current, ceiling: callerAccessEndsAt },
        originalEndDay !== ""
      )
  );
  const canRemoveEnd = $derived(
    originalEndDay !== "" && editingEndDay !== "" && !callerAccessEndsAt && !editingOwner
  );
  const ownerBlockedByEnd = $derived(editingEndDay !== "" && !editingOwner);
  const endShown = $derived(
    member.accessEndsAt ? formatShortDate(accessEndDate(member.accessEndsAt), true) : null
  );

  function toggleExpand() {
    if (!isExpanded) {
      editingRoleIds = (edited.roles ?? []).map((r) => r.roleId ?? "").filter(Boolean);
      editingPermissions = [...(edited.directPermissions ?? [])];
      originalRoleIds = [...editingRoleIds];
      originalPermissions = [...editingPermissions];
      editingLimitTo24Hours = edited.limitTo24Hours ?? false;
      originalLimitTo24Hours = edited.limitTo24Hours ?? false;
      editingEndDay = edited.accessEndsAt ? accessEndDay(edited.accessEndsAt) : "";
      originalEndDay = editingEndDay;
      showDirectPermissions = false;
    }
    onToggleExpand();
  }

  function toggleRole(roleId: string) {
    if (editingRoleIds.includes(roleId)) {
      editingRoleIds = editingRoleIds.filter((r) => r !== roleId);
    } else {
      editingRoleIds = [...editingRoleIds, roleId];
    }
  }

  function handleSave() {
    removalAsked = false;
    onSave({
      roleIds: areRolesDirty ? editingRoleIds : undefined,
      seenRoleIds: areRolesDirty ? originalRoleIds : undefined,
      permissions: arePermissionsDirty ? editingPermissions : undefined,
      seenPermissions: arePermissionsDirty ? originalPermissions : undefined,
      limitTo24Hours: isLimitDirty ? editingLimitTo24Hours : undefined,
      accessEndsAt: isEndDirty
        ? editingEndDay === ""
          ? null
          : accessEndInstant(editingEndDay)
        : undefined,
    });
  }

  function handleCancel() {
    editingRoleIds = [...originalRoleIds];
    editingPermissions = [...originalPermissions];
    editingLimitTo24Hours = originalLimitTo24Hours;
    editingEndDay = originalEndDay;
    onToggleExpand();
  }
</script>

<Card.Root
  class="@container"
  role="group"
  aria-label={member.name ?? "Unknown"}
  aria-describedby={describedBy}
>
  <Card.Header>
    <div class="flex flex-wrap items-start gap-x-4 gap-y-2">
      <UserAvatar name={member.name} size="md" />
      <div class="min-w-0 grow basis-48 space-y-1">
        <Card.Title class="flex items-center gap-2 flex-wrap">
          <span class="truncate">
            {member.name ?? "Unknown"}
          </span>
          {#each member.roles ?? [] as role (role.slug)}
            <Badge variant={member.hasEnded ? "outline" : "secondary"}>
              {role.name ?? role.slug ?? "Unknown"}
            </Badge>
          {/each}
          {#if canSeeRecoveryEmail && member.hasConfirmedRecoveryEmail === false}
            <Tooltip.Provider>
              <Tooltip.Root>
                <Tooltip.Trigger variant="term">
                  <Badge variant="outline">No recovery email</Badge>
                </Tooltip.Trigger>
                <Tooltip.Content class="max-w-64 text-left">
                  This member has no confirmed recovery email. If they lose their sign-in, they
                  cannot use a link sent by email to get back in.
                </Tooltip.Content>
              </Tooltip.Root>
            </Tooltip.Provider>
          {/if}
          {#if member.directPermissions?.length}
            <Badge variant="outline">
              {plural(member.directPermissions.length, [
                "# direct permission",
                "# direct permissions",
              ])}
            </Badge>
          {/if}
          {#if endShown && member.hasEnded}
            <Badge variant="warning">
              <CalendarX class="h-3 w-3" />
              Ended {endShown}
            </Badge>
          {:else if endShown}
            <Badge variant="outline">
              <CalendarClock class="h-3 w-3" />
              Until {endShown}
            </Badge>
          {/if}
        </Card.Title>
        {#if member.label}
          <Card.Description>{member.label}</Card.Description>
        {/if}
        {#if teamReasons.length > 0}
          <ul class="space-y-0.5 text-xs text-muted-foreground" aria-label="Reasons for access">
            {#each member.reasons ?? [] as reason (reason.teamId ?? "direct")}
              <li class="flex flex-wrap items-center gap-x-1.5">
                {#if reason.kind === MemberReasonKind.Team}
                  <Users class="h-3 w-3" />
                  <span>Staff of the team {reason.teamName}</span>
                {:else}
                  <KeyRound class="h-3 w-3" />
                  <span>Direct access</span>
                {/if}
                {#if reason.roles?.length}
                  <span>({formatList(reason.roles.flatMap((r) => r.name ?? r.slug ?? []))})</span>
                {/if}
                {#if reason.limitTo24Hours}
                  <span>Last 24 hours only</span>
                {/if}
                {#if reason.accessEndsAt && reason.hasEnded}
                  <span>Ended {formatShortDate(accessEndDate(reason.accessEndsAt), true)}</span>
                {:else if reason.accessEndsAt}
                  <span>Until {formatShortDate(accessEndDate(reason.accessEndsAt), true)}</span>
                {/if}
              </li>
            {/each}
          </ul>
        {/if}
        {#if member.directLiftsTeamLimit}
          <p class="text-xs text-muted-foreground">
            This member's direct access has no 24-hour limit, so the 24-hour limit of the team does
            not apply.
          </p>
        {/if}
        {#if outlastsCaller}
          <p id={outlastsReasonId} class="text-xs text-muted-foreground">
            This member's access lasts longer than yours.
          </p>
        {/if}
        {#if showsAboveReason}
          <p id={aboveReasonId} class="text-xs text-muted-foreground">
            {#if readsMoreHistory}
              This member can see more history than you can give. You cannot change their access or
              remove them.
            {:else}
              This member has a permission that you cannot give. You cannot remove them or change
              their end date or 24-hour limit.
            {/if}
          </p>
        {/if}
        {#if showsFromTeamReason}
          <p id={fromTeamReasonId} class="text-xs text-muted-foreground">
            This member has access only through a team. To change it, stop the team's access to this
            site.
          </p>
        {/if}
      </div>
      <div class="ml-auto flex shrink-0 items-center gap-2">
        {#if canViewHistory && member.subjectId}
          <Button
            variant="outline"
            size="sm"
            href={resolve(`settings/members/history?member=${member.subjectId}`)}
            aria-label={historyLabel}
          >
            <History class="mr-1.5 h-3.5 w-3.5" />
            View history
          </Button>
        {/if}
        {#if canEdit}
          <Button variant="outline" size="sm" onclick={toggleExpand}>
            <Settings2 class="mr-1.5 h-3.5 w-3.5" />
            {isExpanded ? "Close" : viewOnly ? "View" : "Edit"}
          </Button>
        {/if}
        {#if canManage && !isSelf && !outlastsCaller && !accessFromTeamOnly}
          <ConfirmDialog
            bind:open={removalOpen}
            title="Remove member"
            confirmLabel="Remove"
            busy={isRemoving}
            onConfirm={() => {
              removalAsked = true;
              onRemove();
            }}
          >
            {#snippet trigger(props)}
              <Button
                {...props}
                variant="outline-destructive"
                size="icon-sm"
                aria-label="Remove member"
                aria-describedby={showsAboveReason ? aboveReasonId : undefined}
                disabled={isSaving || showsAboveReason}
                aria-disabled={isRemoving || undefined}
              >
                {#if isSaving || isRemoving}
                  <Loader2 class="h-3.5 w-3.5 animate-spin" />
                {:else}
                  <Trash2 class="h-3.5 w-3.5" />
                {/if}
              </Button>
            {/snippet}
            {#snippet description()}
              {#if member.name}
                Remove {member.name} from the tenant? They will lose access to all tenant data.
              {:else}
                Remove this member from the tenant? They will lose access to all tenant data.
              {/if}
            {/snippet}
            <FormError issues={dialogSaysProblem ? problem : null} focusOnShow />
          </ConfirmDialog>
        {/if}
      </div>
    </div>
    <!-- The person can be in the editor of another member, whose focus this must not take. -->
    <FormError
      issues={dialogSaysProblem ? null : problem}
      focusOnShow={isExpanded && !removalAsked}
      class="mt-2"
    />
  </Card.Header>

  {#if isExpanded && canEdit && isSelf}
    <Card.Content class="border-t pt-4">
      <p class="text-sm text-muted-foreground">
        You cannot change your own roles or permissions. Ask another member who can manage members
        to change them for you.
      </p>
    </Card.Content>
  {:else if isExpanded && canEdit && viewOnly}
    <Card.Content class="space-y-4 border-t pt-4">
      <div class="space-y-2">
        <Label>Permissions from roles</Label>
        <div class="rounded-lg border p-3 bg-muted/30">
          <PermissionSummary
            permissions={(member.roles ?? []).flatMap((r) => r.permissions ?? [])}
          />
        </div>
      </div>
      {#if (member.directPermissions ?? []).length > 0}
        <div class="space-y-2">
          <Label>Direct permissions</Label>
          <PermissionCategorySelector selected={member.directPermissions ?? []} readonly />
        </div>
      {/if}
    </Card.Content>
  {:else if isExpanded && canEdit}
    <Card.Content class="space-y-4 border-t pt-4">
      <!-- Role selection -->
      <div class="space-y-2">
        <Label>Roles</Label>
        {#if !roles}
          <RolesUnread query={rolesQuery} />
        {:else}
          <div class="grid gap-2 @sm:grid-cols-2">
            {#each ungrantableHeldRoles as role (role.roleId)}
              <div class="flex items-center gap-2">
                <Checkbox id="member-role-{member.subjectId}-{role.roleId}" checked disabled />
                <label
                  for="member-role-{member.subjectId}-{role.roleId}"
                  class="text-sm text-muted-foreground select-none"
                >
                  {role.name}
                </label>
              </div>
            {/each}
            {#each grantableRoles as role (role.id)}
              {@const summary = roleSummary(role)}
              <div>
                <div class="flex items-center gap-2">
                  <Checkbox
                    id="member-role-{member.subjectId}-{role.id}"
                    checked={editingRoleIds.includes(role.id ?? "")}
                    disabled={isOwnerRole(role.id) && ownerBlockedByEnd}
                    aria-describedby={
                      isOwnerRole(role.id) && ownerBlockedByEnd
                        ? `member-owner-reason-${member.subjectId}`
                        : summary
                          ? `member-role-summary-${member.subjectId}-${role.id}`
                          : undefined
                    }
                    onCheckedChange={() => toggleRole(role.id ?? "")}
                  />
                  <label
                    for="member-role-{member.subjectId}-{role.id}"
                    class="cursor-pointer text-sm text-foreground select-none"
                  >
                    {role.name}
                  </label>
                </div>
                {#if summary}
                  <RoleSummary
                    {summary}
                    id="member-role-summary-{member.subjectId}-{role.id}"
                    class="pl-6"
                  />
                {/if}
              </div>
            {/each}
          </div>
          {#if ownerBlockedByEnd && grantableRoles.some((r) => isOwnerRole(r.id))}
            <p id="member-owner-reason-{member.subjectId}" class="text-xs text-muted-foreground">
              Clear the access end date before you make this member an owner.
            </p>
          {/if}
          {#if ungrantableHeldRoles.length > 0}
            <p class="text-xs text-muted-foreground">
              You cannot change a role that gives more access than you have.
            </p>
          {/if}
        {/if}
      </div>

      <Separator />

      <!-- Permission summary from roles -->
      <div class="space-y-2">
        <Label>Permissions from roles</Label>
        <div class="rounded-lg border p-3 bg-muted/30">
          <PermissionSummary permissions={rolePermissions} />
        </div>
      </div>

      <Separator />

      <!-- Direct permissions (collapsible) -->
      <Collapsible.Root
        open={showDirectPermissions}
        onOpenChange={(open: boolean) => (showDirectPermissions = open)}
      >
        <Collapsible.Trigger>
          {#snippet child({ props }: { props: Record<string, unknown> })}
            <Button {...props} variant="subtle" size="inline" class="w-full justify-start">
              {#if showDirectPermissions}
                <ChevronUp class="h-4 w-4" />
              {:else}
                <ChevronDown class="h-4 w-4" />
              {/if}
              Direct permissions (advanced)
            </Button>
          {/snippet}
        </Collapsible.Trigger>
        <Collapsible.Content>
          <div class="mt-3">
            <PermissionCategorySelector
              bind:selected={editingPermissions}
              grantedByRoles={rolePermissions}
              lockedAtoms={member.lockedPermissions}
            />
          </div>
        </Collapsible.Content>
      </Collapsible.Root>

      <Separator />

      <div class="flex items-start gap-2 rounded-md border p-3 bg-muted/30">
        <Checkbox
          id="member-limit-24h-{member.subjectId}"
          checked={editingLimitTo24Hours}
          disabled={showsAboveReason}
          aria-describedby={showsAboveReason ? aboveReasonId : undefined}
          onCheckedChange={(checked: boolean) => {
            editingLimitTo24Hours = checked === true;
          }}
        />
        <div class="flex-1">
          <label
            for="member-limit-24h-{member.subjectId}"
            class="text-sm font-medium cursor-pointer select-none"
          >
            Only last 24 hours
          </label>
          <p class="text-xs text-muted-foreground mt-0.5">
            Restrict this member to only the most recent 24 hours of data.
          </p>
        </div>
      </div>

      <div class="space-y-2">
        <AccessEndField
          id="member-access-end-{member.subjectId}"
          bind:value={editingEndDay}
          now={now.current}
          isOwner={editingOwner}
          ceiling={callerAccessEndsAt}
          forMember
          hasStoredEnd={originalEndDay !== ""}
          disabled={showsAboveReason}
        />
        {#if canRemoveEnd && !showsAboveReason}
          <Button variant="outline" size="sm" onclick={() => (editingEndDay = "")}>
            Remove the end date
          </Button>
        {/if}
      </div>

      <!-- Cancel / Save - only when dirty -->
      {#if isDirty}
        <div class="flex gap-3">
          <Button variant="outline" class="flex-1" onclick={handleCancel}>Cancel</Button>
          <Button
            class="flex-1"
            disabled={isSaving || isRemoving || !endOffered}
            onclick={handleSave}
          >
            {#if isSaving}
              <Loader2 class="mr-1.5 h-4 w-4 animate-spin" />
            {/if}
            Save changes
          </Button>
        </div>
      {/if}
    </Card.Content>
  {:else}
    <Card.Content>
      <div class="flex flex-wrap gap-x-6 gap-y-1 text-xs text-muted-foreground">
        {#if member.limitTo24Hours}
          <span class="flex items-center gap-1.5 text-warning">
            <Clock class="h-3 w-3" />
            24-hour limit
          </span>
        {/if}
        <span class="flex items-center gap-1.5">
          <Clock class="h-3 w-3" />
          Joined {formatMediumDateTime(member.sysCreatedAt)}
        </span>
        {#if member.lastUsedAt}
          <span class="flex items-center gap-1.5">
            <Clock class="h-3 w-3" />
            Last active {formatMediumDateTime(member.lastUsedAt)}
          </span>
        {/if}
      </div>
    </Card.Content>
  {/if}
</Card.Root>
