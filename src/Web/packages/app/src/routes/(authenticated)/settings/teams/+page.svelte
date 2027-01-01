<script lang="ts">
  import { tick } from "svelte";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { demoSubjectAccess } from "#lib/authorization/demo-subject.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Plus from "@lucide/svelte/icons/plus";
  import UsersRound from "@lucide/svelte/icons/users-round";
  import { createTeam, getMyTeams } from "#lib/api/generated/teams.generated.remote.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { teamNameMaxLength } from "#lib/teams/limits.js";
  import { memberKindLabel } from "#lib/teams/member-kind.svelte.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import TeamsUnavailable from "#lib/components/teams/TeamsUnavailable.svelte";

  const refused = $derived(!demoSubjectAccess(page.data).canReadTeams);
  const teamsQuery = $derived(refused ? null : getMyTeams());
  retainQuery(() => teamsQuery);
  const myTeams = $derived(teamsQuery?.current);
  const teams = $derived(myTeams?.items ?? []);

  let creatingOpen = $state(false);
  let name = $state("");
  let creating = $state(false);
  let createError = $state<string | null>(null);
  let nameInput = $state<HTMLInputElement | null>(null);

  async function startCreate() {
    creatingOpen = true;
    name = "";
    createError = null;
    await tick();
    nameInput?.focus();
  }

  async function create() {
    const trimmed = name.trim();
    if (!trimmed || creating) return;
    creating = true;
    createError = null;
    try {
      const team = await createTeam({ name: trimmed });
      await goto(resolve("/(authenticated)/people/teams/[teamId]", { teamId: team.id ?? "" }));
    } catch (err) {
      createError = describeSubmitError(
        err,
        "Could not create the team. Try again.",
        teamProblemMessages()
      );
    } finally {
      creating = false;
    }
  }
</script>

<svelte:head>
  <title>Teams - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl space-y-6 p-3 @md:p-6">
  <div class="flex flex-wrap items-center gap-3">
    <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <UsersRound class="h-6 w-6 text-primary" aria-hidden="true" />
    </div>
    <div class="min-w-0 flex-1">
      <h1 class="text-2xl font-bold tracking-tight">Teams</h1>
      <p class="text-muted-foreground">The teams that you are a member of.</p>
    </div>
    {#if myTeams?.canCreate && teams.length > 0 && !creatingOpen}
      <Button onclick={startCreate}>
        <Plus aria-hidden="true" />
        Create team
      </Button>
    {/if}
  </div>

  {#if refused}
    <TeamsUnavailable />
  {:else if teamsQuery?.error}
    <Alert.Root variant="destructive">
      <AlertTriangle class="h-4 w-4" />
      <Alert.Title>Could not load your teams</Alert.Title>
      <Alert.Description>
        {remoteErrorMessage(teamsQuery?.error, "Reload the page to try again.")}
      </Alert.Description>
    </Alert.Root>
  {:else if !myTeams}
    <div class="flex items-center justify-center py-12">
      <Loader2 class="h-8 w-8 animate-spin text-muted-foreground" aria-label="Loading your teams" />
    </div>
  {:else}
    {#if creatingOpen}
      <form
        class="space-y-2"
        aria-label="Create a team"
        onsubmit={(e) => {
          e.preventDefault();
          void create();
        }}
      >
        <div class="flex flex-col gap-2 @md:flex-row @md:items-center">
          <Input
            bind:ref={nameInput}
            bind:value={name}
            maxlength={teamNameMaxLength}
            autocomplete="off"
            aria-label="Team name"
            placeholder="Team name"
            class="@md:max-w-sm"
          />
          <div class="flex gap-2">
            <Button type="submit" disabled={creating || name.trim() === ""}>
              {#if creating}
                <Loader2 class="animate-spin" aria-hidden="true" />
              {/if}
              Create team
            </Button>
            <Button
              type="button"
              variant="ghost"
              disabled={creating}
              onclick={() => (creatingOpen = false)}
            >
              Cancel
            </Button>
          </div>
        </div>
        <p class="text-sm text-muted-foreground">
          You are the first manager of a team that you create.
        </p>
        {#if createError}
          <p class="text-sm text-destructive" role="alert">{createError}</p>
        {/if}
      </form>
    {/if}

    {#if teams.length === 0 && !creatingOpen}
      <EmptyState
        variant="dashed"
        art="people-group"
        title="You are not a member of a team"
        headingLevel={2}
        body="A team lets staff, such as camp or clinic staff, see the people who give the team access."
      >
        {#snippet action()}
          {#if myTeams.canCreate}
            <Button onclick={startCreate}>
              <Plus aria-hidden="true" />
              Create team
            </Button>
          {/if}
        {/snippet}
      </EmptyState>
    {:else if teams.length > 0}
      <Card.Root size="flush">
        <ul class="divide-y" aria-label="Your teams">
          {#each teams as team (team.id)}
            <li>
              <a
                class="flex items-center justify-between gap-3 px-4 py-3 transition-colors hover:bg-accent/50 focus-visible:bg-accent/50 focus-visible:outline-hidden focus-visible:-outline-offset-2 @md:px-6"
                href={resolve("/(authenticated)/people/teams/[teamId]", { teamId: team.id ?? "" })}
              >
                <span class="flex min-w-0 items-center gap-2">
                  <span class="truncate font-medium">{team.name}</span>
                  <Badge variant="secondary" size="sm">{memberKindLabel(team.kind)}</Badge>
                </span>
                <ChevronRight class="h-4 w-4 shrink-0 text-muted-foreground" aria-hidden="true" />
              </a>
            </li>
          {/each}
        </ul>
      </Card.Root>
    {/if}

    {#if !myTeams.canCreate}
      <p class="text-sm text-muted-foreground">
        The operator of this site limits who can create a team.
      </p>
    {/if}
  {/if}
</div>
