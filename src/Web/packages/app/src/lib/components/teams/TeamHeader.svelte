<script lang="ts">
  import { Key } from "@nocturne/ui/keys";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { demoSubjectAccess } from "#lib/authorization/demo-subject.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import Ellipsis from "@lucide/svelte/icons/ellipsis";
  import Flag from "@lucide/svelte/icons/flag";
  import LogOut from "@lucide/svelte/icons/log-out";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import UserPlus from "@lucide/svelte/icons/user-plus";
  import UsersRound from "@lucide/svelte/icons/users-round";
  import {
    deleteTeam,
    removeManager,
    removeStaff,
    renameTeam,
  } from "#lib/api/generated/teams.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import { accessEndDate } from "#lib/components/members/access-end.js";
  import { teamNameMaxLength } from "#lib/teams/limits.js";
  import { MANAGER_KIND, STAFF_KIND } from "#lib/teams/member-kind.svelte.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import type { TeamDetail } from "@nocturne/api-client";

  interface Props {
    teamId: string;
    team: TeamDetail;
    onInvite: () => void;
    /** Called with true as the caller leaves or deletes the team, and false if that fails. */
    onLeaving: (leaving: boolean) => void;
  }

  let { teamId, team, onInvite, onLeaving }: Props = $props();

  const access = $derived(demoSubjectAccess(page.data));
  const isManager = $derived(team.callerKind === MANAGER_KIND);
  const isStaff = $derived(team.callerKind === STAFF_KIND);
  const callerId = $derived(page.data.user?.subjectId);
  const ownEnd = $derived(team.ownStaff?.hasEnded ? team.ownStaff.narrowing?.endsAt : undefined);

  const staffCount = $derived((team.staff ?? []).filter((s) => !s.hasEnded).length);
  const peopleCount = $derived((team.sites ?? []).filter((s) => !s.hasEnded).length);
  const waitingCount = $derived(
    (team.invites ?? []).length + (team.staffInvites ?? []).length + (team.accessLinks ?? []).length
  );

  let draft = $state<string | null>(null);
  const name = $derived(draft ?? team.name ?? "");
  let renaming = $state(false);
  let renameError = $state<string | null>(null);

  async function rename() {
    const trimmed = name.trim();
    if (renaming) return;
    if (!trimmed || trimmed === team.name) {
      draft = null;
      return;
    }
    renaming = true;
    renameError = null;
    try {
      await renameTeam({ teamId, request: { name: trimmed } });
      draft = null;
    } catch (err) {
      renameError = describeSubmitError(
        err,
        "Could not rename the team. Try again.",
        teamProblemMessages()
      );
    } finally {
      renaming = false;
    }
  }

  let confirmingLeave = $state(false);
  let confirmingDelete = $state(false);
  let actionError = $state<string | null>(null);
  let deleting = $state(false);

  const leaveBlocked = $derived(
    isManager ? !!team.isLastManager : !callerId || access.persona !== null
  );
  const leaveReason = $derived(
    isManager && team.isLastManager
      ? "A team must keep one manager. Invite another manager before you leave."
      : isStaff && access.persona !== null
        ? "You cannot leave a team in the demo."
        : null
  );

  async function leave() {
    if (!callerId) return;
    onLeaving(true);
    actionError = null;
    try {
      if (isManager) await removeManager({ teamId, subjectId: callerId });
      else await removeStaff({ teamId, subjectId: callerId });
      await goto(resolve("/(authenticated)/settings/teams"));
    } catch (err) {
      onLeaving(false);
      actionError = describeSubmitError(
        err,
        "Could not leave the team. Try again.",
        teamProblemMessages()
      );
    }
  }

  async function remove() {
    deleting = true;
    actionError = null;
    try {
      await deleteTeam(teamId);
      onLeaving(true);
      await goto(resolve("/(authenticated)/settings/teams"));
    } catch (err) {
      actionError = describeSubmitError(
        err,
        "Could not delete the team. Try again.",
        teamProblemMessages()
      );
    } finally {
      deleting = false;
    }
  }
</script>

<div class="flex flex-wrap items-start gap-x-3 gap-y-3">
  <div class="flex size-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
    <UsersRound class="size-6 text-primary" aria-hidden="true" />
  </div>
  <div class="min-w-0 flex-1 basis-56">
    {#if isManager}
      <h1>
        <Input
          variant="title"
          size="page-title"
          aria-label="Team name"
          maxlength={teamNameMaxLength}
          autocomplete="off"
          value={name}
          disabled={renaming}
          oninput={(e) => (draft = e.currentTarget.value)}
          onchange={rename}
          onkeydown={(e) => {
            if (e.key === Key.Escape) {
              draft = null;
              e.currentTarget.blur();
            }
          }}
        />
      </h1>
    {:else}
      <h1 class="truncate text-2xl font-bold tracking-tight">{team.name}</h1>
    {/if}
    <p class="text-sm text-muted-foreground" data-testid="team-facts">
      {#if isManager}
        {plural((team.managers ?? []).length, ["# manager", "# managers"])}
        · {plural(staffCount, ["# staff member", "# staff members"])}
        · {plural(peopleCount, ["# person", "# people"])}
        {#if waitingCount > 0}
          · {plural(waitingCount, ["# link waits", "# links wait"])}
        {/if}
      {:else if ownEnd}
        Your access through this team ended on {formatMediumDate(accessEndDate(ownEnd))}.
      {:else if isStaff}
        You are staff of this team.
      {/if}
    </p>
    {#if renameError}
      <p class="text-sm text-destructive" role="alert">{renameError}</p>
    {/if}
  </div>
  <div class="flex items-center gap-2">
    {#if isManager}
      <Button onclick={onInvite} data-testid="team-invite">
        <UserPlus aria-hidden="true" />
        Invite
      </Button>
    {/if}
    <DropdownMenu.Root>
      <DropdownMenu.Trigger>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          <Button
            {...props}
            variant="ghost"
            size="icon-touch"
            aria-label="More actions for the team"
          >
            <Ellipsis aria-hidden="true" />
          </Button>
        {/snippet}
      </DropdownMenu.Trigger>
      <DropdownMenu.Content align="end" class="w-64">
        <DropdownMenu.Item onSelect={() => goto(resolve("/(authenticated)/people/rules"))}>
          <Flag aria-hidden="true" />
          Flag rules
        </DropdownMenu.Item>
        <DropdownMenu.Separator />
        <DropdownMenu.Item
          disabled={leaveBlocked}
          onSelect={() => (confirmingLeave = true)}
          class="items-start"
        >
          <LogOut aria-hidden="true" class="mt-0.5" />
          <span class="flex flex-col">
            Leave team
            {#if leaveReason}
              <span class="text-xs text-muted-foreground">{leaveReason}</span>
            {/if}
          </span>
        </DropdownMenu.Item>
        {#if isManager && team.canDelete}
          <DropdownMenu.Item variant="destructive" onSelect={() => (confirmingDelete = true)}>
            <Trash2 aria-hidden="true" />
            Delete team
          </DropdownMenu.Item>
        {/if}
      </DropdownMenu.Content>
    </DropdownMenu.Root>
  </div>
</div>

{#if actionError}
  <p class="text-sm text-destructive" role="alert">{actionError}</p>
{/if}

<ConfirmDialog
  bind:open={confirmingLeave}
  title="Leave team"
  confirmLabel="Leave team"
  destructive
  onConfirm={leave}
>
  {#snippet description()}
    {#if isManager}
      Leave {team.name}? You lose access to the team. A manager of the team must add you again.
    {:else if ownEnd}
      Leave {team.name}? A manager of the team must invite you again.
    {:else}
      Leave {team.name}? You stop seeing the sites that the team has access to and that let you in.
      A manager of the team must invite you again.
    {/if}
  {/snippet}
</ConfirmDialog>

<ConfirmDialog
  bind:open={confirmingDelete}
  title="Delete team"
  confirmLabel="Delete team"
  destructive
  busy={deleting}
  onConfirm={remove}
>
  {#snippet description()}
    Delete {team.name}? Every manager and staff member loses the team. You cannot undo this.
  {/snippet}
</ConfirmDialog>
