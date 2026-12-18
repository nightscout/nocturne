<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { getMyTeams } from "#lib/api/generated/teams.generated.remote.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { demoSubjectAccess } from "#lib/authorization/demo-subject.js";
  import FlagRulesEditor from "#lib/components/people/FlagRulesEditor.svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { MANAGER_KIND } from "#lib/teams/member-kind.svelte.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Flag from "@lucide/svelte/icons/flag";

  const access = $derived(demoSubjectAccess(page.data));
  /**
   * The demo persona is one account every visitor shares, so no visitor changes a rule the next one
   * sees.
   */
  const inDemo = $derived(access.persona !== null);
  const teamsQuery = $derived(access.canReadTeams ? getMyTeams() : null);
  retainQuery(() => teamsQuery);
  const teams = $derived(teamsQuery?.current?.items ?? []);
</script>

<svelte:head>
  <title>Flag rules - Nocturne</title>
</svelte:head>

<div class="container mx-auto max-w-3xl space-y-6 p-4 md:p-6">
  <div class="space-y-2">
    {#if page.data.tenantless}
      <Button variant="ghost" size="sm" href={resolve("/(authenticated)/settings/teams")}>
        <ArrowLeft class="size-4" aria-hidden="true" />
        Teams
      </Button>
    {:else}
      <Button variant="ghost" size="sm" href={resolve("/(authenticated)/people")}>
        <ArrowLeft class="size-4" aria-hidden="true" />
        People
      </Button>
    {/if}
    <div class="flex items-center gap-3">
      <div class="flex size-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
        <Flag class="size-6 text-primary" aria-hidden="true" />
      </div>
      <div>
        <h1 class="text-2xl font-bold">Flag rules</h1>
        <p class="text-sm text-muted-foreground">
          A person who meets a rule shows in Flagged on the People page. The rules of a team apply
          for all of its staff.
        </p>
      </div>
    </div>
    {#if inDemo}
      <p class="text-sm text-muted-foreground" data-testid="flag-rules-demo">
        You cannot change flag rules in the demo.
      </p>
    {/if}
  </div>

  {#each teams as team (team.id)}
    {@const manages = team.kind === MANAGER_KIND}
    <Card.Root data-testid="flag-rules-team">
      <Card.Header>
        <Card.Title>{team.name}</Card.Title>
        <Card.Description>
          {#if manages}
            The rules of this team. You manage the team, so you can change them.
          {:else}
            The rules of this team. Only a manager of the team can change them.
          {/if}
        </Card.Description>
      </Card.Header>
      <Card.Content>
        <FlagRulesEditor
          owner={{ kind: "team", teamId: team.id ?? "" }}
          canEdit={manages && !inDemo}
        />
      </Card.Content>
    </Card.Root>
  {/each}

  <Card.Root data-testid="flag-rules-own">
    <Card.Header>
      <Card.Title>Your rules</Card.Title>
      <Card.Description>Only you see your rules.</Card.Description>
    </Card.Header>
    <Card.Content>
      <FlagRulesEditor owner={{ kind: "personal" }} canEdit={!inDemo} />
    </Card.Content>
  </Card.Root>
</div>
