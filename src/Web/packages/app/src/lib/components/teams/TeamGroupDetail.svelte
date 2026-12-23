<script lang="ts">
  import { Key } from "@nocturne/ui/keys";
  import { tick } from "svelte";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import ChevronLeft from "@lucide/svelte/icons/chevron-left";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Plus from "@lucide/svelte/icons/plus";
  import X from "@lucide/svelte/icons/x";
  import AddToGroupDialog from "#lib/components/teams/AddToGroupDialog.svelte";
  import {
    addGroupMembers,
    deleteGroup,
    removeGroupPerson,
    removeGroupStaff,
    renameGroup,
  } from "#lib/api/generated/teams.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { plural } from "#lib/utils/plural.js";
  import { teamNameMaxLength } from "#lib/teams/limits.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import type { TeamGroup, TeamSiteAccess, TeamStaffMember } from "@nocturne/api-client";

  interface Props {
    teamId: string;
    group: TeamGroup;
    sites: TeamSiteAccess[];
    staff: TeamStaffMember[];
    /** The team's staff see only the people in their groups. */
    narrowsToGroups: boolean;
  }

  let { teamId, group, sites, staff, narrowsToGroups }: Props = $props();

  const groupId = $derived(group.id ?? "");
  const people = $derived(group.people ?? []);
  const members = $derived(group.staff ?? []);
  const peopleToAdd = $derived(
    sites
      .filter((s) => !s.hasEnded && !people.some((p) => p.tenantId === s.tenantId))
      .map((s) => ({ id: s.tenantId ?? "", name: s.displayName ?? "" }))
  );
  const staffToAdd = $derived(
    staff
      .filter((s) => !s.hasEnded && !members.some((m) => m.subjectId === s.subjectId))
      .map((s) => ({ id: s.subjectId ?? "", name: s.displayName ?? "" }))
  );

  let renaming = $state(false);
  let draft = $state("");
  let busy = $state<string | null>(null);
  let error = $state<string | null>(null);
  let addingPeople = $state(false);
  let addingStaff = $state(false);
  let nameInput = $state<HTMLInputElement | null>(null);
  let heading = $state<HTMLElement | null>(null);

  async function run(
    key: string,
    failure: string,
    command: () => Promise<unknown>
  ): Promise<boolean> {
    if (busy !== null) return false;
    busy = key;
    error = null;
    try {
      await command();
      return true;
    } catch (err) {
      error = describeSubmitError(err, failure, teamProblemMessages());
      return false;
    } finally {
      busy = null;
    }
  }

  async function startRename() {
    draft = group.name ?? "";
    renaming = true;
    await tick();
    nameInput?.select();
  }

  async function endRename() {
    renaming = false;
    await tick();
    heading?.focus();
  }

  async function rename() {
    const name = draft.trim();
    if (!name || name === group.name) {
      await endRename();
      return;
    }
    if (
      await run("rename", "Could not rename the group. Try again.", () =>
        renameGroup({ teamId, groupId, request: { name } })
      )
    ) {
      await endRename();
    }
  }

  /**
   * Removes a row, then moves focus to the next row's remove button, or else to the column's
   * heading.
   */
  async function removeRow(button: HTMLElement, remove: () => Promise<boolean>) {
    const item = button.closest("li");
    const next = (
      item?.nextElementSibling ?? item?.previousElementSibling
    )?.querySelector<HTMLElement>("button");
    const columnHeading = button.closest("section")?.querySelector<HTMLElement>("h3");
    if (await remove()) {
      await tick();
      (next ?? columnHeading)?.focus();
    }
  }

  async function removeGroup() {
    if (
      await run("delete", "Could not remove the group. Try again.", () =>
        deleteGroup({ teamId, groupId })
      )
    ) {
      await goto(resolve("/(authenticated)/people/teams/[teamId]/groups", { teamId }));
    }
  }
</script>

<div class="space-y-6">
  <Button
    variant="ghost"
    size="sm"
    href={resolve("/(authenticated)/people/teams/[teamId]/groups", { teamId })}
    class="-ml-2"
  >
    <ChevronLeft aria-hidden="true" />
    All groups
  </Button>

  <div class="flex flex-wrap items-center justify-between gap-2">
    {#if renaming}
      <form
        class="flex min-w-0 flex-1 flex-wrap items-center gap-2"
        aria-label="Rename the group"
        onsubmit={(e) => {
          e.preventDefault();
          void rename();
        }}
      >
        <Input
          bind:ref={nameInput}
          bind:value={draft}
          maxlength={teamNameMaxLength}
          autocomplete="off"
          aria-label="Group name"
          class="max-w-sm"
          onkeydown={(e) => {
            if (e.key === Key.Escape) void endRename();
          }}
        />
        <Button type="submit" size="touch-sm" disabled={busy !== null || draft.trim() === ""}>
          {#if busy === "rename"}
            <Loader2 class="animate-spin" aria-hidden="true" />
          {/if}
          Save
        </Button>
        <Button
          type="button"
          variant="ghost"
          size="touch-sm"
          disabled={busy !== null}
          onclick={endRename}
        >
          Cancel
        </Button>
      </form>
    {:else}
      <h2
        bind:this={heading}
        tabindex="-1"
        class="min-w-0 truncate text-lg font-semibold outline-none"
      >
        {group.name}
      </h2>
      <div class="flex gap-1">
        <Button variant="ghost" size="touch-sm" disabled={busy !== null} onclick={startRename}>
          Rename
        </Button>
        <ConfirmDialog
          title="Remove group"
          confirmLabel="Remove group"
          destructive
          busy={busy === "delete"}
          onConfirm={removeGroup}
        >
          {#snippet trigger(props)}
            <Button {...props} variant="ghost-destructive" size="touch-sm" disabled={busy !== null}>
              Remove group
            </Button>
          {/snippet}
          {#snippet description()}
            {#if narrowsToGroups}
              Remove the group {group.name}? Its staff stop seeing its people through the team,
              unless they are in another group together.
            {:else}
              Remove the group {group.name}? No access changes now, because staff see every person
              the team follows.
            {/if}
          {/snippet}
        </ConfirmDialog>
      </div>
    {/if}
  </div>

  {#if group.hasNobodyCurrent && (people.length > 0 || members.length > 0)}
    <p class="text-sm text-muted-foreground">
      No person or staff member in this group has current access. You can remove the group.
    </p>
  {/if}
  {#if error}
    <p class="text-sm text-destructive" role="alert">{error}</p>
  {/if}

  <div class="grid gap-6 @2xl:grid-cols-2">
    {@render column({
      title: "People",
      count: plural(people.length, ["# person", "# people"]),
      addLabel: "Add people",
      canAdd: peopleToAdd.length > 0,
      empty: "No person is in this group.",
      noneToAdd: sites.some((s) => !s.hasEnded)
        ? "Every person that the team follows is in this group."
        : "The team has no current access to a person. A site must give the team access first.",
      rows: people.map((p) => ({
        id: p.tenantId ?? "",
        name: p.displayName ?? "",
        ended: !!p.hasEnded,
      })),
      onAdd: () => (addingPeople = true),
      onRemove: (row) =>
        run(`person:${row.id}`, "Could not remove the person from the group. Try again.", () =>
          removeGroupPerson({ teamId, groupId, tenantId: row.id })
        ),
      removeKey: "person",
    })}
    {@render column({
      title: "Staff",
      count: plural(members.length, ["# staff member", "# staff members"]),
      addLabel: "Add staff",
      canAdd: staffToAdd.length > 0,
      empty: "No staff member is in this group.",
      noneToAdd: staff.some((s) => !s.hasEnded)
        ? "Every current staff member is in this group."
        : "The team has no current staff.",
      rows: members.map((m) => ({
        id: m.subjectId ?? "",
        name: m.displayName ?? "",
        ended: !!m.hasEnded,
      })),
      onAdd: () => (addingStaff = true),
      onRemove: (row) =>
        run(`staff:${row.id}`, "Could not remove the staff member from the group. Try again.", () =>
          removeGroupStaff({ teamId, groupId, subjectId: row.id })
        ),
      removeKey: "staff",
    })}
  </div>
</div>

{#snippet column(spec: {
  title: string;
  count: string;
  addLabel: string;
  canAdd: boolean;
  empty: string;
  noneToAdd: string;
  rows: { id: string; name: string; ended: boolean }[];
  onAdd: () => void;
  onRemove: (row: { id: string; name: string }) => Promise<boolean>;
  removeKey: string;
})}
  <section class="space-y-3" aria-label={spec.title}>
    <div class="flex items-center justify-between gap-2">
      <h3 tabindex="-1" class="text-sm font-semibold outline-none">
        {spec.title}
        <span class="font-normal text-muted-foreground">· {spec.count}</span>
      </h3>
      {#if spec.canAdd}
        <Button variant="outline" size="touch-sm" disabled={busy !== null} onclick={spec.onAdd}>
          <Plus aria-hidden="true" />
          {spec.addLabel}
        </Button>
      {/if}
    </div>
    {#if spec.rows.length === 0}
      <p class="text-sm text-muted-foreground">{spec.empty}</p>
    {:else}
      <Card.Root size="flush">
        <ul class="divide-y">
          {#each spec.rows as row (row.id)}
            <li class="flex items-center justify-between gap-2 py-1 pr-2 pl-4">
              <span class="flex min-w-0 items-center gap-2 text-sm">
                <span class="truncate">{row.name}</span>
                {#if row.ended}
                  <Badge variant="outline" size="sm">Access ended</Badge>
                {/if}
              </span>
              <Button
                variant="ghost"
                size="icon-touch"
                aria-label={`Remove ${row.name} from ${group.name}`}
                disabled={busy !== null}
                onclick={(e) => removeRow(e.currentTarget, () => spec.onRemove(row))}
              >
                {#if busy === `${spec.removeKey}:${row.id}`}
                  <Loader2 class="animate-spin" aria-hidden="true" />
                {:else}
                  <X aria-hidden="true" />
                {/if}
              </Button>
            </li>
          {/each}
        </ul>
      </Card.Root>
    {/if}
    {#if !spec.canAdd}
      <p class="text-xs text-muted-foreground">{spec.noneToAdd}</p>
    {/if}
  </section>
{/snippet}

<AddToGroupDialog
  bind:open={addingPeople}
  title={`Add people to ${group.name}`}
  candidates={peopleToAdd}
  searchLabel="Search people"
  submitLabel={(count) =>
    count === 0 ? "Add people" : plural(count, ["Add # person", "Add # people"])
  }
  failure="Could not add the people. No one was added. Try again."
  add={(tenantIds) =>
    addGroupMembers({ teamId, groupId, request: { tenantIds, staffSubjectIds: [] } })
  }
/>

<AddToGroupDialog
  bind:open={addingStaff}
  title={`Add staff to ${group.name}`}
  candidates={staffToAdd}
  searchLabel="Search staff"
  submitLabel={(count) =>
    count === 0 ? "Add staff" : plural(count, ["Add # staff member", "Add # staff members"])
  }
  failure="Could not add the staff. No one was added. Try again."
  add={(staffSubjectIds) =>
    addGroupMembers({ teamId, groupId, request: { tenantIds: [], staffSubjectIds } })
  }
/>
