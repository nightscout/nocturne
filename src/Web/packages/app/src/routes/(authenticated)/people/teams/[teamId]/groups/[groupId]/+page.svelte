<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import ManagersOnly from "#lib/components/teams/ManagersOnly.svelte";
  import TeamGroupDetail from "#lib/components/teams/TeamGroupDetail.svelte";
  import { REACH_THEIR_GROUPS } from "#lib/teams/staff-reach.svelte.js";
  import { teamPage } from "#lib/teams/team-page.svelte.js";

  const ctx = teamPage();
  const team = $derived(ctx.team);
  const group = $derived((team.groups ?? []).find((g) => g.id === page.params.groupId));
</script>

<svelte:head>
  <title>{group?.name ?? "Group"} - {team.name} - Nocturne</title>
</svelte:head>

{#if !ctx.isManager}
  <ManagersOnly teamId={ctx.teamId} />
{:else if group}
  <TeamGroupDetail
    teamId={ctx.teamId}
    {group}
    sites={team.sites ?? []}
    staff={team.staff ?? []}
    narrowsToGroups={team.staffReach === REACH_THEIR_GROUPS}
  />
{:else}
  <p class="text-sm text-muted-foreground">
    This team has no such group.
    <a
      class="underline underline-offset-4"
      href={resolve("/(authenticated)/people/teams/[teamId]/groups", { teamId: ctx.teamId })}
    >
      See all groups
    </a>
  </p>
{/if}
