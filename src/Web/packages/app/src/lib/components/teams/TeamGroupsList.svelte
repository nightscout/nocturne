<script lang="ts">
  import type { Snippet } from "svelte";
  import { tick } from "svelte";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Plus from "@lucide/svelte/icons/plus";
  import { createGroup } from "#lib/api/generated/teams.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { plural } from "#lib/utils/plural.js";
  import { teamNameMaxLength } from "#lib/teams/limits.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import type { TeamGroup } from "@nocturne/api-client";

  interface Props {
    teamId: string;
    groups: TeamGroup[];
    /** Which people the staff reach, under the description. */
    reach?: Snippet;
  }

  let { teamId, groups, reach }: Props = $props();

  const headingId = $props.id();

  let adding = $state(false);
  let name = $state("");
  let creating = $state(false);
  let error = $state<string | null>(null);
  let nameInput = $state<HTMLInputElement | null>(null);

  async function startAdding() {
    adding = true;
    name = "";
    error = null;
    await tick();
    nameInput?.focus();
  }

  async function create() {
    const trimmed = name.trim();
    if (!trimmed || creating) return;
    creating = true;
    error = null;
    try {
      const created = await createGroup({ teamId, request: { name: trimmed } });
      adding = false;
      if (created.id) {
        await goto(
          resolve("/(authenticated)/people/teams/[teamId]/groups/[groupId]", {
            teamId,
            groupId: created.id,
          })
        );
      }
    } catch (err) {
      error = describeSubmitError(
        err,
        "Could not add the group. Try again.",
        teamProblemMessages()
      );
    } finally {
      creating = false;
    }
  }
</script>

<section class="space-y-3" aria-labelledby={headingId}>
  <div class="flex flex-wrap items-center justify-between gap-2">
    <h2 id={headingId} class="text-lg font-semibold">Groups</h2>
    {#if !adding && groups.length > 0}
      <Button variant="outline" size="touch-sm" onclick={startAdding}>
        <Plus aria-hidden="true" />
        New group
      </Button>
    {/if}
  </div>
  <p class="text-sm text-muted-foreground">
    A group puts staff together with the people they look after, for example one group for each
    cabin or clinic.
  </p>
  {@render reach?.()}

  {#if adding}
    <form
      class="flex flex-col gap-2 @md:flex-row @md:items-center"
      aria-label="New group"
      onsubmit={(e) => {
        e.preventDefault();
        void create();
      }}
    >
      <Input
        bind:ref={nameInput}
        bind:value={name}
        maxlength={teamNameMaxLength}
        autocomplete="off"
        aria-label="Group name"
        placeholder="Group name"
        class="@md:max-w-sm"
      />
      <div class="flex gap-2">
        <Button type="submit" size="touch-sm" disabled={creating || name.trim() === ""}>
          {#if creating}
            <Loader2 class="animate-spin" aria-hidden="true" />
          {/if}
          Add group
        </Button>
        <Button
          type="button"
          variant="ghost"
          size="touch-sm"
          disabled={creating}
          onclick={() => (adding = false)}
        >
          Cancel
        </Button>
      </div>
    </form>
    {#if error}
      <p class="text-sm text-destructive" role="alert">{error}</p>
    {/if}
  {/if}

  {#if groups.length === 0 && !adding}
    <EmptyState
      variant="dashed"
      art="people-group"
      size="compact"
      title="This team has no groups"
      headingLevel={3}
      body="Without groups, each staff member sees every person whose site lets them in."
    >
      {#snippet action()}
        <Button variant="outline" onclick={startAdding}>
          <Plus aria-hidden="true" />
          New group
        </Button>
      {/snippet}
    </EmptyState>
  {:else if groups.length > 0}
    <Card.Root size="flush">
      <ul class="divide-y">
        {#each groups as group (group.id)}
          {@const people = (group.people ?? []).length}
          {@const staff = (group.staff ?? []).length}
          <li>
            <a
              href={resolve("/(authenticated)/people/teams/[teamId]/groups/[groupId]", {
                teamId,
                groupId: group.id ?? "",
              })}
              class="flex items-center gap-3 px-4 py-3 transition-colors hover:bg-accent/50 focus-visible:bg-accent/50 focus-visible:outline-none @md:px-6"
            >
              <span class="min-w-0 flex-1">
                <span class="block truncate font-medium">{group.name}</span>
                <span class="block text-sm text-muted-foreground">
                  {plural(people, ["# person", "# people"])} · {plural(staff, [
                    "# staff member",
                    "# staff members",
                  ])}
                  {#if group.hasNobodyCurrent && (people > 0 || staff > 0)}
                    · No one in it has current access
                  {/if}
                </span>
              </span>
              <ChevronRight class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
            </a>
          </li>
        {/each}
      </ul>
    </Card.Root>
  {/if}
</section>
