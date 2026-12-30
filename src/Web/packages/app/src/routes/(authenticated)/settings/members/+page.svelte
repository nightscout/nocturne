<script lang="ts">
  import { createMessageState } from "#lib/hooks/message-state.svelte.js";
  import MessageBanner from "#lib/forms/MessageBanner.svelte";
  import { page } from "$app/state";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { describeSubmitError } from "#lib/forms/index.js";
  import {
    describeRemoteError,
    errorStatus,
    type ProblemCodeMessages,
  } from "#lib/forms/submit-error.js";
  import { SvelteMap, SvelteSet } from "svelte/reactivity";
  import { slide } from "svelte/transition";
  import { flip } from "svelte/animate";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Users from "@lucide/svelte/icons/users";
  import Link from "@lucide/svelte/icons/link";
  import ShieldAlert from "@lucide/svelte/icons/shield-alert";
  import Globe from "@lucide/svelte/icons/globe";
  import Lock from "@lucide/svelte/icons/lock";
  import ScrollText from "@lucide/svelte/icons/scroll-text";
  import History from "@lucide/svelte/icons/history";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import { getRoles } from "#lib/api/generated/roles.generated.remote.js";
  import { getShareLink } from "#lib/api/generated/shareLinks.generated.remote.js";
  import {
    getMembers,
    listInvites,
    revokeInvite,
    removeMember,
    updateMember,
    getTeamAccess,
    getTeamStaffBlocks,
    stopTeamAccess,
  } from "#lib/api/generated/memberInvites.generated.remote.js";
  import {
    getPendingRequests,
    approveRequest,
    denyRequest,
  } from "#lib/api/generated/membershipRequests.generated.remote.js";
  import CreateInviteCard from "#lib/components/members/CreateInviteCard.svelte";
  import PendingInvitesList from "#lib/components/members/PendingInvitesList.svelte";
  import PendingRequestsList from "#lib/components/members/PendingRequestsList.svelte";
  import MemberCard, { type MemberChanges } from "#lib/components/members/MemberCard.svelte";
  import TeamAccessList from "#lib/components/members/TeamAccessList.svelte";
  import TeamStaffBlocksSection from "#lib/components/members/TeamStaffBlocksSection.svelte";
  import GuestLinksSection from "#lib/components/members/GuestLinksSection.svelte";
  import WrappedLinksSection from "#lib/components/members/WrappedLinksSection.svelte";
  import PublicAccessCard from "#lib/components/members/PublicAccessCard.svelte";
  import MembershipRequestsCard from "#lib/components/members/MembershipRequestsCard.svelte";
  import RolesSection from "#lib/components/members/RolesSection.svelte";
  import LockedOutMembers from "#lib/components/members/LockedOutMembers.svelte";
  import SettingsLinkCard from "#lib/components/settings/SettingsLinkCard.svelte";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { giveAccessProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import { MemberReasonKind } from "@nocturne/api-client";
  import { plural } from "#lib/utils/plural.js";

  const granted = $derived(page.data.effectivePermissions ?? []);
  const canInvite = $derived(satisfiesScope(granted, "members.invite"));
  const handedOff = $derived(isHandedOffSession());
  const canManageMembers = $derived(
    satisfiesScope(granted, "members.manage") || satisfiesScope(granted, "sharing.manage")
  );
  const canListRoles = $derived(
    canInvite ||
      satisfiesScope(granted, "members.manage") ||
      satisfiesScope(granted, "roles.manage")
  );
  const canReviewRequests = $derived(satisfiesScope(granted, "members.manage"));
  const canEditMemberRoles = $derived(satisfiesScope(granted, "members.manage"));
  const canManageSharing = $derived(satisfiesScope(granted, "sharing.manage"));
  const canManageRoles = $derived(satisfiesScope(granted, "roles.manage"));
  const canViewAudit = $derived(satisfiesScope(granted, "audit.read"));
  const canViewMemberHistory = $derived(satisfiesScope(granted, "members.manage"));
  // GuestLinksSection self-gates on this; mirror it so the access-denied card isn't shown to a
  // guest-link-only user who can still use the guest-links section.
  const canCreateGuestLinks = $derived(satisfiesScope(granted, "sharing.guest"));

  // Queries
  const canListMembers = $derived(canInvite || canManageMembers);
  const membersQuery = $derived(canListMembers ? getMembers() : null);
  const invitesQuery = $derived(canInvite ? listInvites() : null);
  const rolesQuery = $derived(canListRoles ? getRoles() : null);
  const teamAccessQuery = $derived(canListMembers ? getTeamAccess() : null);
  const staffBlocksQuery = $derived(canListMembers ? getTeamStaffBlocks() : null);
  const pendingRequestsQuery = $derived(canReviewRequests ? getPendingRequests() : null);
  const shareQuery = $derived(canManageSharing ? getShareLink() : null);
  retainQuery(() => membersQuery);
  retainQuery(() => invitesQuery);
  retainQuery(() => rolesQuery);
  retainQuery(() => teamAccessQuery);
  retainQuery(() => staffBlocksQuery);
  retainQuery(() => pendingRequestsQuery);
  retainQuery(() => shareQuery);

  // Data
  const allMembers = $derived(membersQuery?.current ?? []);
  const invites = $derived(invitesQuery?.current ?? []);
  const activeInvites = $derived(invites.filter((i) => i.isValid || i.makerMayNotGive));
  const allRoles = $derived(rolesQuery?.current ?? []);
  const teamsWithAccess = $derived(teamAccessQuery?.current ?? []);
  const pendingRequests = $derived(pendingRequestsQuery?.current ?? []);
  const share = $derived(shareQuery?.current ?? null);

  const callerRow = $derived(allMembers.find((m) => m.subjectId === page.data.user?.subjectId));
  const callerAccessEndsAt = $derived(callerRow?.accessEndsAt);

  const callerDirect = $derived(
    (callerRow?.reasons ?? []).find((r) => r.kind === MemberReasonKind.Direct && !r.hasEnded)
  );
  /** The owner role is held only directly; the server checks it again on every decision. */
  const callerIsOwner = $derived((callerDirect?.roles ?? []).some((role) => role.slug === "owner"));
  /** A team's access is bounded by the caller's direct reason alone, not by their summed end. */
  const callerDirectEndsAt = $derived(callerDirect?.accessEndsAt ?? undefined);

  // Header status chips
  const memberCount = $derived(allMembers.filter((m) => !m.isSystemSubject).length);
  const publicStatus = $derived(
    !share?.enabled
      ? "Members only"
      : share.fullHistory
        ? "Public · all history"
        : "Public · last 24h"
  );

  const memberProblemMessages: ProblemCodeMessages = {
    member_access_from_team:
      "This member has access only through a team. To change it, stop the team's access to this site.",
    ...giveAccessProblemMessages(),
    membership_request_own:
      "You cannot approve your own request. Ask another member to approve it.",
  };

  // --- UI state ---

  let showCreateInvite = $state(false);

  // --- Member edit state ---
  let expandedMember = $state<string | null>(null);
  // By subject id or invite id. Several rows can be busy at once, so a refusal stays with its row,
  // where the message of another row does not replace it.
  const savingMembers = new SvelteSet<string>();
  const removingMembers = new SvelteSet<string>();
  const memberProblems = new SvelteMap<string, string>();
  const revokingInvites = new SvelteSet<string>();
  const inviteProblems = new SvelteMap<string, string>();
  let stoppingTeamId = $state<string | null>(null);

  // Visible members — system subjects (e.g. Public) are managed via the
  // public access card above, not as removable/editable cards.
  const visibleMembers = $derived(allMembers.filter((m) => !m.isSystemSubject));

  const message = createMessageState({ clearAfterMs: 3000 });

  function toggleExpandMember(memberId: string) {
    memberProblems.delete(memberId);
    if (expandedMember === memberId) {
      expandedMember = null;
    } else {
      expandedMember = memberId;
    }
  }

  async function saveMemberChanges(memberId: string, subjectId: string, changes: MemberChanges) {
    savingMembers.add(subjectId);
    memberProblems.delete(subjectId);
    const { roleIds, seenRoleIds, permissions, seenPermissions, limitTo24Hours, accessEndsAt } =
      changes;
    try {
      await updateMember({
        id: memberId,
        request: {
          roleIds,
          seenRoleIds,
          directPermissions: permissions,
          seenDirectPermissions: seenPermissions,
          limitTo24Hours,
          accessEndsAt: accessEndsAt ?? undefined,
          clearAccessEnd: accessEndsAt === null,
        },
      });
      message.success("Member updated successfully.", { wash: true });
      if (expandedMember === subjectId) expandedMember = null;
    } catch (e) {
      memberProblems.set(
        subjectId,
        describeSubmitError(e, "Failed to update member. Try again.", memberProblemMessages)
      );
    } finally {
      savingMembers.delete(subjectId);
    }
  }

  async function handleStopTeamAccess(teamId: string) {
    stoppingTeamId = teamId;
    message.clear();
    try {
      await stopTeamAccess(teamId);
      message.success("Access of the team stopped.", { wash: false });
    } catch (err) {
      message.error(
        describeRemoteError(err, "Failed to stop the access of the team. Try again.", {
          missing: () => "This team no longer has access.",
          forbiddenReason: true,
          serverError: false,
        })
      );
      if (errorStatus(err) === 404) void teamAccessQuery?.refresh();
    } finally {
      stoppingTeamId = null;
    }
  }

  async function handleApproveRequest(requestId: string, roleIds: string[], accessEndsAt?: string) {
    message.clear();
    try {
      await approveRequest({ id: requestId, request: { roleIds, accessEndsAt } });
      message.success("Membership request approved.", { wash: true });
    } catch (err) {
      message.error(
        describeSubmitError(err, "Failed to approve request. Try again.", memberProblemMessages)
      );
    }
  }

  async function handleDenyRequest(requestId: string) {
    message.clear();
    try {
      await denyRequest(requestId);
      message.success("Membership request denied.", { wash: false });
    } catch (err) {
      message.error(describeSubmitError(err, "Failed to deny request. Try again."));
    }
  }
</script>

<svelte:head>
  <title>Sharing & privacy - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl p-3 @md:p-6 space-y-6">
  <!-- Page header -->
  <div class="flex flex-col gap-4 @md:flex-row @md:items-start @md:justify-between">
    <div class="flex items-center gap-3">
      <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
        <Users class="h-6 w-6 text-primary" />
      </div>
      <div>
        <h1 class="text-2xl font-bold tracking-tight">Sharing &amp; privacy</h1>
        <p class="text-muted-foreground">
          Control who can see your data, and what they can do with it.
        </p>
      </div>
    </div>
    <div class="flex flex-wrap items-center gap-2">
      {#if canManageSharing && shareQuery?.current !== undefined}
        <span
          class="inline-flex h-8 items-center gap-2 rounded-full bg-secondary px-3 text-xs font-medium"
        >
          {#if share?.enabled}
            <Globe class="h-3.5 w-3.5 text-success" />
          {:else}
            <Lock class="h-3.5 w-3.5 text-muted-foreground" />
          {/if}
          {publicStatus}
        </span>
      {/if}
      {#if canListMembers && membersQuery?.current}
        <span
          class="inline-flex h-8 items-center gap-2 rounded-full bg-secondary px-3 text-xs font-medium"
        >
          <Users class="h-3.5 w-3.5 text-muted-foreground" />
          {plural(memberCount, ["# member", "# members"])}
        </span>
      {/if}
    </div>
  </div>

  <MessageBanner message={message.current} />

  <PublicAccessCard signInRequired={handedOff} />

  <!-- Membership requests (independent of public access) -->
  <MembershipRequestsCard />

  <!-- Members & invites -->
  {#if canManageMembers || canInvite}
    <div class="space-y-4">
      <h2 class="flex items-center gap-2 text-lg font-semibold">
        <Users class="h-5 w-5" />
        Members &amp; invites
      </h2>

      {#if canEditMemberRoles}
        <LockedOutMembers signInRequired={handedOff} />
      {/if}

      {#if canManageMembers}
        <!-- Pending Requests -->
        {#if pendingRequestsQuery?.current === undefined && pendingRequestsQuery?.error}
          <ReadFailed
            compact
            message="Could not load the pending requests."
            query={pendingRequestsQuery}
          />
        {:else if pendingRequests.length > 0}
          <PendingRequestsList
            requests={pendingRequests}
            roles={allRoles}
            {callerAccessEndsAt}
            onApprove={handleApproveRequest}
            onDeny={handleDenyRequest}
          />
        {/if}

        {#if membersQuery?.current === undefined && membersQuery?.error}
          <ReadFailed message="Could not load the members." query={membersQuery} />
        {:else if membersQuery?.current === undefined}
          <ReadPending />
        {:else if visibleMembers.length === 0}
          <EmptyState
            art="people-group"
            variant="card"
            title="No members"
            body="Invite someone to share your data."
          />
        {:else}
          {#each visibleMembers as member (member.subjectId)}
            <div transition:slide={{ duration: 300 }} animate:flip={{ duration: 300 }}>
              <MemberCard
                {member}
                roles={allRoles}
                canEditRoles={canEditMemberRoles}
                canManage={canEditMemberRoles}
                canViewHistory={canViewMemberHistory}
                canSeeRecoveryEmail={canEditMemberRoles}
                currentSubjectId={page.data.user?.subjectId}
                {callerAccessEndsAt}
                isExpanded={expandedMember === member.subjectId}
                isSaving={savingMembers.has(member.subjectId!)}
                isRemoving={removingMembers.has(member.subjectId!)}
                problem={memberProblems.get(member.subjectId!)}
                onToggleExpand={() => toggleExpandMember(member.subjectId!)}
                onSave={(changes) => saveMemberChanges(member.id!, member.subjectId!, changes)}
                onRemove={async () => {
                  const { subjectId } = member;
                  if (!subjectId || removingMembers.has(subjectId)) return;
                  removingMembers.add(subjectId);
                  memberProblems.delete(subjectId);
                  message.clear();
                  try {
                    await removeMember(subjectId);
                    message.success("Member removed successfully.", { wash: false });
                  } catch (e) {
                    memberProblems.set(
                      subjectId,
                      describeSubmitError(
                        e,
                        "Failed to remove member. Try again.",
                        memberProblemMessages
                      )
                    );
                  } finally {
                    removingMembers.delete(subjectId);
                  }
                }}
              />
            </div>
          {/each}
        {/if}
      {/if}

      <!-- Create Invite Link (inline card) -->
      {#if canInvite && handedOff}
        <SignInGate reason="Sign in again to make an invite link." />
      {:else if canInvite}
        {#if showCreateInvite}
          <CreateInviteCard
            roles={allRoles}
            {callerAccessEndsAt}
            onCancel={() => (showCreateInvite = false)}
          />
        {:else}
          <Button
            variant="dashed"
            size="lg"
            class="w-full"
            onclick={() => (showCreateInvite = true)}
          >
            <Link class="h-4 w-4" />
            Create invite link
          </Button>
        {/if}
      {/if}

      <!-- Pending Invites -->
      {#if invitesQuery?.current === undefined && invitesQuery?.error}
        <ReadFailed compact message="Could not load the pending invites." query={invitesQuery} />
      {:else if canInvite && activeInvites.length > 0 && !showCreateInvite}
        <PendingInvitesList
          invites={activeInvites}
          revoking={revokingInvites}
          problems={inviteProblems}
          onRevoke={async (inviteId) => {
            revokingInvites.add(inviteId);
            inviteProblems.delete(inviteId);
            message.clear();
            try {
              await revokeInvite(inviteId);
              message.success("Invite revoked successfully.", { wash: false });
            } catch (err) {
              inviteProblems.set(
                inviteId,
                describeSubmitError(err, "Failed to revoke invite. Try again.")
              );
            } finally {
              revokingInvites.delete(inviteId);
            }
          }}
        />
      {/if}
    </div>
  {/if}

  {#if canListMembers}
    {#if teamAccessQuery?.current === undefined && teamAccessQuery?.error}
      <ReadFailed
        compact
        message="Could not load the teams that have access."
        query={teamAccessQuery}
      />
    {/if}
    <TeamAccessList
      teams={teamsWithAccess}
      canStop={canEditMemberRoles}
      canDecide={canEditMemberRoles && callerIsOwner}
      roles={rolesQuery?.current}
      rolesFailed={rolesQuery?.current == null && !!rolesQuery?.error}
      onRetryRoles={() => void rolesQuery?.refresh()}
      limitForced={page.data.limitTo24Hours === true}
      callerAccessEndsAt={callerDirectEndsAt}
      currentSubjectId={page.data.user?.subjectId}
      linkedTeamId={page.url.searchParams.get("team")}
      stoppingId={stoppingTeamId}
      onStop={handleStopTeamAccess}
      onStale={() => void teamAccessQuery?.refresh()}
      onSuccess={(text) => {
        message.success(text, { wash: false });
      }}
    />
    {#if staffBlocksQuery?.current === undefined && staffBlocksQuery?.error}
      <ReadFailed
        compact
        message="Could not load the people who are stopped."
        query={staffBlocksQuery}
      />
    {/if}
    <TeamStaffBlocksSection
      blocks={staffBlocksQuery?.current ?? []}
      canDecide={canEditMemberRoles && callerIsOwner}
      onSuccess={(text) => {
        message.success(text, { wash: false });
      }}
    />
  {/if}

  <!-- Temporary Guest Links (self-gates on sharing.guest) -->
  <GuestLinksSection signInRequired={handedOff} />

  <!-- Public year in review links (self-gates on sharing.manage) -->
  <WrappedLinksSection signInRequired={handedOff} />

  <!-- Roles & permissions -->
  {#if canManageRoles}
    <RolesSection />
  {/if}

  {#if canViewMemberHistory}
    <SettingsLinkCard
      link={{
        title: "Member history",
        description: "Review who gave or took access to your data, and when.",
        href: "/settings/members/history",
        icon: History,
      }}
    />
  {/if}

  <!-- Lives here because who reached the data, and when, is the question this page answers. -->
  {#if canViewAudit}
    <SettingsLinkCard
      link={{
        title: "Audit log",
        description: "Review changes and access history.",
        href: "/settings/audit",
        icon: ScrollText,
      }}
    />
  {/if}

  {#if
    !canInvite &&
    !canManageMembers &&
    !canManageSharing &&
    !canManageRoles &&
    !canCreateGuestLinks &&
    !canViewAudit
  }
    <Card.Root>
      <Card.Content class="flex flex-col items-center justify-center py-12 text-center">
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-destructive/10"
        >
          <ShieldAlert class="h-6 w-6 text-destructive" />
        </div>
        <h2 class="text-lg font-semibold">Access denied</h2>
        <p class="mt-2 max-w-sm text-sm text-muted-foreground">
          You do not have permission to manage sharing or members. Contact your tenant administrator
          for access.
        </p>
      </Card.Content>
    </Card.Root>
  {/if}
</div>
