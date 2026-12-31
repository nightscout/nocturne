<script lang="ts">
  import type { Snippet } from "svelte";
  import { tick } from "svelte";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import * as InputGroup from "#lib/components/ui/input-group/index.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Search from "@lucide/svelte/icons/search";
  import StaffNarrowing from "#lib/components/teams/StaffNarrowing.svelte";
  import StaffNarrowingFields, {
    NO_CEILING,
    ceilingSlug,
  } from "#lib/components/teams/StaffNarrowingFields.svelte";
  import {
    accessEndDay,
    accessEndInstant,
    isAccessEndChoiceValid,
  } from "#lib/components/members/access-end.js";
  import { removeStaff, updateStaff } from "#lib/api/generated/teams.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import type {
    SeenTeamStaff,
    TeamGroup,
    TeamStaffMember,
    TeamSuggestableRole,
  } from "@nocturne/api-client";

  interface Props {
    teamId: string;
    teamName: string;
    staff: TeamStaffMember[];
    groups: TeamGroup[];
    roles: TeamSuggestableRole[];
    /** The team's staff see only the people in their groups. */
    narrowsToGroups: boolean;
    onInvite: () => void;
    /** Which people the staff reach, under the heading. */
    reach?: Snippet;
  }

  let { teamId, teamName, staff, groups, roles, narrowsToGroups, onInvite, reach }: Props =
    $props();

  /** From this many staff the list offers a search. */
  const SEARCH_FROM = 11;

  const now = new Now(60_000);
  const headingId = $props.id();

  let query = $state("");
  const shown = $derived(
    query.trim() === ""
      ? staff
      : staff.filter((m) =>
          (m.displayName ?? "").toLocaleLowerCase().includes(query.trim().toLocaleLowerCase())
        )
  );
  const groupsOf = $derived(
    new Map(
      staff.map((m) => [
        m.subjectId ?? "",
        groups
          .filter((g) => (g.staff ?? []).some((s) => s.subjectId === m.subjectId))
          .map((g) => g.name ?? ""),
      ])
    )
  );

  let editingId = $state<string | null>(null);
  let ceiling = $state(NO_CEILING);
  let limitTo24Hours = $state(false);
  let endDay = $state("");
  /** What the person changes from. A later read of the staff does not change what they see here. */
  let opened = $state.raw<SeenTeamStaff>({ limitTo24Hours: false });
  let saving = $state(false);
  let editError = $state<string | null>(null);

  const keepsStoredEnd = $derived(!!opened.endsAt && endDay === accessEndDay(opened.endsAt));
  const endIsOffered = $derived(
    keepsStoredEnd || isAccessEndChoiceValid(endDay, { now: now.current })
  );

  function startEdit(member: TeamStaffMember) {
    editingId = member.subjectId ?? null;
    opened = {
      roleCeilingSlug: member.narrowing?.roleCeilingSlug,
      limitTo24Hours: member.narrowing?.limitTo24Hours ?? false,
      endsAt: member.narrowing?.endsAt,
    };
    ceiling = opened.roleCeilingSlug ?? NO_CEILING;
    limitTo24Hours = opened.limitTo24Hours ?? false;
    endDay = opened.endsAt ? accessEndDay(opened.endsAt) : "";
    editError = null;
  }

  let list = $state<HTMLUListElement>();

  async function closeEdit() {
    const closedId = editingId;
    editingId = null;
    editError = null;
    if (!closedId) return;
    await tick();
    list?.querySelector<HTMLElement>(`[data-staff-edit="${CSS.escape(closedId)}"]`)?.focus();
  }

  async function save(subjectId: string) {
    if (saving || !endIsOffered) return;
    saving = true;
    editError = null;
    let saved = false;
    try {
      await updateStaff({
        teamId,
        subjectId,
        request: {
          roleCeilingSlug: ceilingSlug(ceiling),
          limitTo24Hours,
          endsAt: keepsStoredEnd
            ? opened.endsAt
            : endDay === ""
              ? undefined
              : accessEndInstant(endDay),
          seen: opened,
        },
      });
      saved = true;
    } catch (err) {
      editError = describeSubmitError(
        err,
        "Could not save the change. Try again.",
        teamProblemMessages()
      );
    } finally {
      saving = false;
    }
    if (saved) await closeEdit();
  }

  let removingId = $state<string | null>(null);
  let removeError = $state<string | null>(null);

  async function remove(subjectId: string) {
    removingId = subjectId;
    removeError = null;
    try {
      await removeStaff({ teamId, subjectId });
      if (editingId === subjectId) editingId = null;
    } catch (err) {
      removeError = describeSubmitError(
        err,
        "Could not remove the staff member. Try again.",
        teamProblemMessages()
      );
    } finally {
      removingId = null;
    }
    await tick();
    document.getElementById(headingId)?.focus();
  }
</script>

<section class="space-y-3" aria-labelledby={headingId}>
  <div class="flex flex-wrap items-center justify-between gap-2">
    <h2 id={headingId} tabindex="-1" class="text-lg font-semibold outline-none">Staff</h2>
    {#if staff.length >= SEARCH_FROM}
      <InputGroup.Root class="w-full @md:w-64">
        <InputGroup.Addon>
          <Search aria-hidden="true" />
        </InputGroup.Addon>
        <InputGroup.Input
          type="search"
          bind:value={query}
          placeholder="Search staff"
          aria-label="Search staff"
        />
      </InputGroup.Root>
    {/if}
  </div>
  {@render reach?.()}
  {#if removeError}
    <p class="text-sm text-destructive" role="alert">{removeError}</p>
  {/if}
  {#if staff.length === 0}
    <EmptyState
      variant="dashed"
      art="people-group"
      size="compact"
      title="This team has no staff"
      headingLevel={3}
      body="A staff member joins with a link that you send them."
    >
      {#snippet action()}
        <Button variant="outline" onclick={onInvite}>Invite a staff member</Button>
      {/snippet}
    </EmptyState>
  {:else if shown.length === 0}
    <p class="text-sm text-muted-foreground">No staff member matches the search.</p>
  {:else}
    <Card.Root size="flush">
      <ul class="divide-y" bind:this={list}>
        {#each shown as member (member.subjectId)}
          {@const approved = member.sitesApproved ?? 0}
          {@const pending = member.sitesPending ?? 0}
          {@const blocked = member.sitesBlocked ?? 0}
          {@const memberGroups = groupsOf.get(member.subjectId ?? "") ?? []}
          <li class="space-y-4 px-4 py-3 @md:px-6">
            <div class="flex flex-col gap-2 @md:flex-row @md:items-start @md:justify-between">
              <div class="min-w-0 space-y-0.5">
                <p class="flex flex-wrap items-center gap-2">
                  <span class="truncate font-medium">{member.displayName}</span>
                  {#if member.hasEnded}
                    <Badge variant="outline" size="sm">Access ended</Badge>
                  {/if}
                </p>
                <p class="text-sm text-muted-foreground">
                  <StaffNarrowing narrowing={member.narrowing} {roles} hasEnded={member.hasEnded} />
                </p>
                {#if !member.hasEnded}
                  <p class="text-sm text-muted-foreground">
                    {#if narrowsToGroups && member.inNoGroup}
                      In no group. Sees no one through the team.
                    {:else if narrowsToGroups && approved > 0}
                      {plural(approved, [
                        "Sees # person through the team.",
                        "Sees # people through the team.",
                      ])}
                    {:else if narrowsToGroups}
                      Sees no one through the team.
                    {:else if approved > 0}
                      {plural(approved, ["Approved at # site.", "Approved at # sites."])}
                    {/if}
                    {#if pending > 0}
                      {plural(pending, [
                        "Waits for approval at # site.",
                        "Waits for approval at # sites.",
                      ])}
                    {/if}
                    {#if blocked > 0}
                      {plural(blocked, ["Stopped by # site.", "Stopped by # sites."])}
                    {/if}
                    {#if !narrowsToGroups && approved === 0 && pending === 0 && blocked === 0}
                      Not approved at any site.
                    {/if}
                  </p>
                {/if}
                {#if memberGroups.length > 0}
                  <ul
                    class="flex flex-wrap gap-1 pt-1"
                    aria-label={`Groups of ${member.displayName}`}
                  >
                    {#each memberGroups as name (name)}
                      <li><Badge variant="secondary" size="sm">{name}</Badge></li>
                    {/each}
                  </ul>
                {/if}
              </div>
              <div class="flex shrink-0 gap-1">
                <Button
                  variant="ghost"
                  size="sm"
                  aria-label={`Edit ${member.displayName}`}
                  aria-expanded={editingId === member.subjectId}
                  data-staff-edit={member.subjectId}
                  disabled={saving || removingId !== null}
                  onclick={() => (editingId === member.subjectId ? closeEdit() : startEdit(member))}
                >
                  Edit
                </Button>
                <ConfirmDialog
                  title="Remove staff member"
                  confirmLabel="Remove staff member"
                  destructive
                  onConfirm={() => remove(member.subjectId ?? "")}
                >
                  {#snippet trigger(props)}
                    <Button
                      {...props}
                      variant="ghost-destructive"
                      size="sm"
                      aria-label={`Remove ${member.displayName}`}
                      disabled={saving || removingId !== null}
                    >
                      {#if removingId === member.subjectId}
                        <Loader2 class="animate-spin" aria-hidden="true" />
                      {/if}
                      Remove
                    </Button>
                  {/snippet}
                  {#snippet description()}
                    Remove {member.displayName} from {teamName}? They lose what the team gives them
                    at every site.
                  {/snippet}
                </ConfirmDialog>
              </div>
            </div>

            {#if editingId === member.subjectId}
              <form
                class="max-w-xl space-y-4 pb-1"
                novalidate
                aria-label={`Change the access of ${member.displayName}`}
                onsubmit={(e) => {
                  e.preventDefault();
                  void save(member.subjectId ?? "");
                }}
              >
                <StaffNarrowingFields
                  id={`team-staff-${member.subjectId}`}
                  {roles}
                  bind:ceiling
                  bind:limitTo24Hours
                  bind:endDay
                  now={now.current}
                  disabled={saving}
                />
                <p class="text-sm text-muted-foreground">
                  If a site approves the team's staff itself, it must approve them again when the
                  change gives them more.
                </p>
                {#if editError}
                  <p class="text-sm text-destructive" role="alert">{editError}</p>
                {/if}
                <div class="flex gap-2">
                  <Button type="submit" size="sm" disabled={saving || !endIsOffered}>
                    {#if saving}
                      <Loader2 class="animate-spin" aria-hidden="true" />
                    {/if}
                    Save
                  </Button>
                  <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    disabled={saving}
                    onclick={closeEdit}
                  >
                    Cancel
                  </Button>
                </div>
              </form>
            {/if}
          </li>
        {/each}
      </ul>
    </Card.Root>
  {/if}
</section>
