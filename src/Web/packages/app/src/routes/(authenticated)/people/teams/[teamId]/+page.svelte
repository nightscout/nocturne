<script lang="ts">
  import { page } from "$app/state";
  import StaffReachLine from "#lib/components/teams/StaffReachLine.svelte";
  import TeamManagersSection from "#lib/components/teams/TeamManagersSection.svelte";
  import TeamStaffSection from "#lib/components/teams/TeamStaffSection.svelte";
  import WaitingLinks from "#lib/components/teams/WaitingLinks.svelte";
  import YourTeamAccess from "#lib/components/teams/YourTeamAccess.svelte";
  import { REACH_EVERY_PERSON, REACH_THEIR_GROUPS } from "#lib/teams/staff-reach.svelte.js";
  import { teamPage } from "#lib/teams/team-page.svelte.js";

  const ctx = teamPage();
  const team = $derived(ctx.team);
</script>

<svelte:head>
  <title>{ctx.isManager ? "Staff" : "Your access"} - {team.name} - Nocturne</title>
</svelte:head>

{#if ctx.isManager}
  <div class="space-y-8">
    <TeamStaffSection
        teamId={ctx.teamId}
        teamName={team.name ?? ""}
        staff={team.staff ?? []}
        groups={team.groups ?? []}
        roles={team.suggestableRoles ?? []}
        narrowsToGroups={team.staffReach === REACH_THEIR_GROUPS}
        onInvite={() => ctx.openInvite("staff", true)}
      >
        {#snippet reach()}
          <StaffReachLine
            teamId={ctx.teamId}
            staffReach={team.staffReach ?? REACH_EVERY_PERSON}
            accessesOutsideGroups={team.accessesOutsideGroups ?? 0}
          />
        {/snippet}
      </TeamStaffSection>
    <TeamManagersSection
      teamId={ctx.teamId}
      teamName={team.name ?? ""}
      managers={team.managers ?? []}
      callerId={page.data.user?.subjectId}
    />
    <WaitingLinks
      teamId={ctx.teamId}
      managerInvites={team.invites ?? []}
      staffInvites={team.staffInvites ?? []}
      roles={team.suggestableRoles ?? []}
    />
  </div>
{:else}
  <div class="space-y-8">
    {#if team.ownStaff}
      <YourTeamAccess {team} />
    {/if}
    <TeamManagersSection
      teamId={ctx.teamId}
      teamName={team.name ?? ""}
      managerNames={team.managerNames ?? []}
      callerId={page.data.user?.subjectId}
    />
  </div>
{/if}
