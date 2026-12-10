<script lang="ts">
  import type { Snippet } from "svelte";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { demoSubjectAccess } from "#lib/authorization/demo-subject.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import ChevronLeft from "@lucide/svelte/icons/chevron-left";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { getTeam } from "#lib/api/generated/teams.generated.remote.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import InviteDialog from "#lib/components/teams/InviteDialog.svelte";
  import TeamHeader from "#lib/components/teams/TeamHeader.svelte";
  import TeamTabs from "#lib/components/teams/TeamTabs.svelte";
  import TeamsUnavailable from "#lib/components/teams/TeamsUnavailable.svelte";
  import { MANAGER_KIND } from "#lib/teams/member-kind.svelte.js";
  import { REACH_THEIR_GROUPS } from "#lib/teams/staff-reach.svelte.js";
  import { setTeamPage, type InviteKind } from "#lib/teams/team-page.svelte.js";

  let { children }: { children: Snippet } = $props();

  const refused = $derived(!demoSubjectAccess(page.data).canReadTeams);
  const tenantless = $derived(!!page.data.tenantless);
  const teamId = $derived(page.params.teamId ?? "");
  const teamQuery = $derived(refused ? null : getTeam(teamId));
  retainQuery(() => teamQuery);
  const team = $derived(teamQuery?.current);
  const isManager = $derived(team?.callerKind === MANAGER_KIND);

  let leaving = $state(false);
  let inviting = $state(false);
  let inviteKind = $state<InviteKind>("staff");
  let inviteDirect = $state(false);

  function openInvite(kind: InviteKind, direct = false) {
    inviteKind = kind;
    inviteDirect = direct;
    inviting = true;
  }

  setTeamPage({
    get teamId() {
      return teamId;
    },
    get team() {
      // The tabs render only once the team has loaded.
      return team!;
    },
    get isManager() {
      return isManager;
    },
    openInvite,
  });

  /** The kind of link the tab in view adds to: access links on People, staff links elsewhere. */
  const tabKind = $derived<InviteKind>(
    page.route.id === "/(authenticated)/people/teams/[teamId]/people" ? "access" : "staff",
  );

  // The People pages are not served on a host with no tenant, so there the way back is the list of teams.
  const back = $derived(
    tenantless
      ? { href: resolve("/(authenticated)/settings/teams"), label: "Teams" }
      : { href: resolve("/(authenticated)/people"), label: "People" },
  );
</script>

<div class="@container container mx-auto max-w-5xl space-y-6 p-4 @md:p-6">
  <Button variant="ghost" size="sm" href={back.href} class="-ml-2">
    <ChevronLeft aria-hidden="true" />
    {back.label}
  </Button>

  {#if refused}
    <TeamsUnavailable />
  {:else if leaving}
    <div class="flex items-center justify-center py-12">
      <Loader2 class="size-8 animate-spin text-muted-foreground" aria-label="Leaving the team" />
    </div>
  {:else if teamQuery?.error}
    <Alert.Root variant="destructive">
      <AlertTriangle class="h-4 w-4" />
      <Alert.Title>Could not load the team</Alert.Title>
      <Alert.Description>
        {remoteErrorMessage(teamQuery?.error, "Reload the page to try again.")}
      </Alert.Description>
    </Alert.Root>
  {:else if !team}
    <div class="flex items-center justify-center py-12">
      <Loader2 class="size-8 animate-spin text-muted-foreground" aria-label="Loading the team" />
    </div>
  {:else}
    <div class="space-y-4">
      <TeamHeader
        {teamId}
        {team}
        onInvite={() => openInvite(tabKind)}
        onLeaving={(next) => (leaving = next)}
      />
      {#if isManager}
        <TeamTabs {teamId} {team} />
      {/if}
    </div>
    {@render children()}
    {#if isManager}
      <InviteDialog
        bind:open={inviting}
        {teamId}
        roles={team.suggestableRoles ?? []}
        narrowsToGroups={team.staffReach === REACH_THEIR_GROUPS}
        kind={inviteKind}
        direct={inviteDirect}
      />
    {/if}
  {/if}
</div>
