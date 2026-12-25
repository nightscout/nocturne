<!-- The People header's way into the viewer's teams: nothing when they are on none. -->
<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { getMyTeams } from "#lib/api/generated/teams.generated.remote.js";
  import { demoSubjectAccess } from "#lib/authorization/demo-subject.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import UsersRound from "@lucide/svelte/icons/users-round";

  const query = $derived(demoSubjectAccess(page.data).canReadTeams ? getMyTeams() : null);
  const teams = $derived(query?.current?.items ?? []);
</script>

{#if teams.length === 1}
  <Button
    variant="ghost-muted"
    size="sm"
    href={resolve("/(authenticated)/people/teams/[teamId]", { teamId: teams[0].id ?? "" })}
    data-testid="people-teams"
  >
    <UsersRound aria-hidden="true" />
    {teams[0].name}
  </Button>
{:else if teams.length > 1}
  <DropdownMenu.Root>
    <DropdownMenu.Trigger>
      {#snippet child({ props }: { props: Record<string, unknown> })}
        <Button {...props} variant="ghost-muted" size="sm" data-testid="people-teams">
          <UsersRound aria-hidden="true" />
          Teams
          <ChevronDown aria-hidden="true" />
        </Button>
      {/snippet}
    </DropdownMenu.Trigger>
    <DropdownMenu.Content align="end" class="w-56">
      {#each teams as team (team.id)}
        <DropdownMenu.Item
          onSelect={() =>
            goto(resolve("/(authenticated)/people/teams/[teamId]", { teamId: team.id ?? "" }))
          }
        >
          <span class="truncate">{team.name}</span>
        </DropdownMenu.Item>
      {/each}
    </DropdownMenu.Content>
  </DropdownMenu.Root>
{/if}
