<script lang="ts">
  import * as Card from "#lib/components/ui/card/index.js";
  import StaffNarrowing from "#lib/components/teams/StaffNarrowing.svelte";
  import { accessEndDate } from "#lib/components/members/access-end.js";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import type { TeamDetail } from "@nocturne/api-client";

  let { team }: { team: TeamDetail } = $props();

  const ownEnd = $derived(team.ownStaff?.hasEnded ? team.ownStaff.narrowing?.endsAt : undefined);
  const blocked = $derived(team.ownStaff?.sitesBlocked ?? 0);
  const headingId = $props.id();
</script>

<section class="space-y-3" aria-labelledby={headingId}>
  <h2 id={headingId} class="text-lg font-semibold">Your access</h2>
  <Card.Root size="flush">
    <div class="space-y-1 px-4 py-3 text-sm @md:px-6">
      <p>
        <StaffNarrowing
          narrowing={team.ownStaff?.narrowing}
          roles={team.suggestableRoles ?? []}
          hasEnded={team.ownStaff?.hasEnded}
        />
      </p>
      <p class="text-muted-foreground">
        {#if ownEnd}
          Your access through this team ended on {formatMediumDate(accessEndDate(ownEnd))}.
        {:else}
          You see the people whose site gave the team access and lets you in. You cannot manage the
          team.
        {/if}
      </p>
      {#if blocked > 0}
        <p class="text-muted-foreground">
          {plural(blocked, [
            "One site you would see through this team stopped your access.",
            "# sites you would see through this team stopped your access.",
          ])}
        </p>
      {/if}
    </div>
  </Card.Root>
</section>
