<script lang="ts" module>
  /** The ceiling choice for everything the team holds at a site, which the API takes as no slug. */
  export const NO_CEILING = "*";

  export function ceilingSlug(choice: string): string | undefined {
    return choice === NO_CEILING ? undefined : choice;
  }
</script>

<script lang="ts">
  import * as Select from "#lib/components/ui/select/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import AccessEndField from "#lib/components/members/AccessEndField.svelte";
  import LimitTo24HoursField from "#lib/components/teams/LimitTo24HoursField.svelte";
  import type { TeamSuggestableRole } from "@nocturne/api-client";

  interface Props {
    id: string;
    roles: TeamSuggestableRole[];
    /** A role slug, or {@link NO_CEILING}. */
    ceiling: string;
    limitTo24Hours: boolean;
    /** The last day the staff member keeps access, as `YYYY-MM-DD`; empty for no end. */
    endDay: string;
    now: number;
    disabled?: boolean;
  }

  let {
    id,
    roles,
    ceiling = $bindable(NO_CEILING),
    limitTo24Hours = $bindable(false),
    endDay = $bindable(""),
    now,
    disabled = false,
  }: Props = $props();

  const ceilingLabel = $derived(
    ceiling === NO_CEILING
      ? "Everything the team has"
      : (roles.find((r) => r.slug === ceiling)?.name ?? "A role that is no longer offered")
  );
</script>

<div class="space-y-2">
  <Label for={`${id}-ceiling`}>Most that the staff member can have at a site</Label>
  <Select.Root type="single" bind:value={ceiling} {disabled}>
    <Select.Trigger
      id={`${id}-ceiling`}
      class="w-full @md:w-72"
      aria-describedby={`${id}-ceiling-help`}
    >
      {ceilingLabel}
    </Select.Trigger>
    <Select.Content>
      <Select.Item value={NO_CEILING} label="Everything the team has" />
      {#each roles as role (role.slug)}
        <Select.Item value={role.slug ?? ""} label={role.name ?? ""} />
      {/each}
    </Select.Content>
  </Select.Root>
  <p id={`${id}-ceiling-help`} class="text-xs text-muted-foreground">
    A role limits the staff member to what the role gives and what the team has at the site.
  </p>
</div>

<LimitTo24HoursField
  id={`${id}-limit`}
  bind:checked={limitTo24Hours}
  {disabled}
  help="The staff member can see only the most recent 24 hours of data."
/>

<AccessEndField
  id={`${id}-end`}
  bind:value={endDay}
  {now}
  {disabled}
  label="End of the staff member's access (optional)"
/>
