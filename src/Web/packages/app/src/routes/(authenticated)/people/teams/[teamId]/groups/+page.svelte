<script lang="ts">
  import ManagersOnly from "#lib/components/teams/ManagersOnly.svelte";
  import StaffReachLine from "#lib/components/teams/StaffReachLine.svelte";
  import TeamGroupsList from "#lib/components/teams/TeamGroupsList.svelte";
  import { REACH_EVERY_PERSON } from "#lib/teams/staff-reach.svelte.js";
  import { teamPage } from "#lib/teams/team-page.svelte.js";

  const ctx = teamPage();
  const team = $derived(ctx.team);
</script>

<svelte:head>
  <title>Groups - {team.name} - Nocturne</title>
</svelte:head>

{#if ctx.isManager}
  <TeamGroupsList teamId={ctx.teamId} groups={team.groups ?? []}>
    {#snippet reach()}
      <StaffReachLine
        teamId={ctx.teamId}
        staffReach={team.staffReach ?? REACH_EVERY_PERSON}
        accessesOutsideGroups={team.accessesOutsideGroups ?? 0}
      />
    {/snippet}
  </TeamGroupsList>
{:else}
  <ManagersOnly teamId={ctx.teamId} />
{/if}
