<!--
  Which of a team's staff can see one person the team follows. A reason shows only where the team caused
  it; a site's own decisions about a staff member are never named (TeamPersonStaffState).
-->
<script lang="ts">
  import { untrack } from "svelte";
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { getTeamPersonStaff } from "#lib/api/generated/teams.generated.remote.js";
  import { plural } from "#lib/utils/plural.js";
  import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";
  import TeamSiteTerms from "#lib/components/teams/TeamSiteTerms.svelte";
  import {
    PERSON_STAFF_CANNOT,
    PERSON_STAFF_SEES,
    PERSON_STAFF_WAITS,
    personStaffReason,
  } from "#lib/teams/person-staff.svelte.js";
  import type { TeamPersonStaff, TeamSiteAccess } from "@nocturne/api-client";

  interface Props {
    teamId: string;
    site: TeamSiteAccess;
  }

  let { teamId, site }: Props = $props();

  const query = $derived(
    site.hasEnded ? null : getTeamPersonStaff({ teamId, tenantId: site.tenantId ?? "" })
  );

  // A reopened panel can hold a cached answer from before a change made elsewhere; a first open has none.
  $effect(() => {
    const opened = query;
    if (!opened) return;
    untrack(() => {
      if (opened.current !== undefined || opened.error !== undefined)
        void opened.refresh().catch(() => {});
    });
  });

  refreshOnVisible(
    () => void query?.refresh().catch(() => {}),
    undefined,
    () => !site.hasEnded
  );

  const staff = $derived(query?.current?.staff ?? []);
  const sees = $derived(staff.filter((s) => s.state === PERSON_STAFF_SEES));
  const waits = $derived(staff.filter((s) => s.state === PERSON_STAFF_WAITS));
  const cannot = $derived(staff.filter((s) => s.state === PERSON_STAFF_CANNOT));
</script>

<Sheet.Header class="border-b">
  <Sheet.Title>{site.displayName}</Sheet.Title>
  <Sheet.Description>
    <TeamSiteTerms {site} />
  </Sheet.Description>
</Sheet.Header>

<div class="space-y-6 p-4" data-testid="person-staff-panel">
  {#if site.hasEnded}
    <p class="text-sm text-muted-foreground">
      The team's access to this person ended. No staff member sees them through the team.
    </p>
  {:else if query?.error}
    <div class="space-y-2">
      <p class="text-sm text-muted-foreground">The staff of this person did not load.</p>
      <Button variant="outline" size="sm" onclick={() => query?.refresh()}>Try again</Button>
    </div>
  {:else if !query?.current}
    <p class="text-sm text-muted-foreground">Loading…</p>
  {:else if staff.length === 0}
    <p class="text-sm text-muted-foreground">This team has no staff.</p>
  {:else}
    {@render group(
      plural(sees.length, [
        "# staff member can see this person",
        "# staff members can see this person",
      ]),
      sees
    )}
    {#if waits.length > 0}
      {@render group(
        plural(waits.length, ["# waits for the site's approval", "# wait for the site's approval"]),
        waits
      )}
    {/if}
    {#if cannot.length > 0}
      {@render group(
        plural(cannot.length, ["# cannot see this person", "# cannot see this person"]),
        cannot
      )}
    {/if}
    <p class="text-xs text-muted-foreground">A reason shows only when the team caused it.</p>
  {/if}
</div>

{#snippet group(title: string, members: TeamPersonStaff[])}
  <section class="space-y-2">
    <h3 class="text-sm font-semibold">{title}</h3>
    {#if members.length > 0}
      <ul class="divide-y border-y">
        {#each members as member (member.subjectId)}
          {@const reason = personStaffReason(member.reason)}
          <li class="flex flex-wrap items-baseline justify-between gap-x-3 py-2 text-sm">
            <span class="font-medium">{member.displayName}</span>
            {#if reason}
              <span class="text-muted-foreground">{reason}</span>
            {/if}
          </li>
        {/each}
      </ul>
    {/if}
  </section>
{/snippet}
