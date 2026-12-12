<script lang="ts">
  import TeamPeopleList from "#lib/components/teams/TeamPeopleList.svelte";
  import ManagersOnly from "#lib/components/teams/ManagersOnly.svelte";
  import WaitingLinks from "#lib/components/teams/WaitingLinks.svelte";
  import { teamPage } from "#lib/teams/team-page.svelte.js";

  const ctx = teamPage();
  const team = $derived(ctx.team);
</script>

<svelte:head>
  <title>People - {team.name} - Nocturne</title>
</svelte:head>

{#if ctx.isManager}
  <div class="space-y-8">
    <TeamPeopleList
      teamId={ctx.teamId}
      sites={team.sites ?? []}
      groups={team.groups ?? []}
      onInvite={() => ctx.openInvite("access", true)}
    />
    <WaitingLinks
      teamId={ctx.teamId}
      accessLinks={team.accessLinks ?? []}
      roles={team.suggestableRoles ?? []}
    />
  </div>
{:else}
  <ManagersOnly teamId={ctx.teamId} />
{/if}
