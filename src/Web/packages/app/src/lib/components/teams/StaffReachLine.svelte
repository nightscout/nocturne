<!--
  Which people the team's staff see, as one sentence over the lists it governs, and the dialog that
  changes it. The dialog states what the change takes away before it is made.
-->
<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { setStaffReach } from "#lib/api/generated/teams.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { plural } from "#lib/utils/plural.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import { REACH_EVERY_PERSON, REACH_THEIR_GROUPS } from "#lib/teams/staff-reach.svelte.js";

  interface Props {
    teamId: string;
    /** A TeamStaffReach value. */
    staffReach: string;
    /** How many accesses of a staff member to a person stop if the team narrows to its groups now. */
    accessesOutsideGroups: number;
  }

  let { teamId, staffReach, accessesOutsideGroups }: Props = $props();

  const narrows = $derived(staffReach === REACH_THEIR_GROUPS);
  const uid = $props.id();

  let open = $state(false);
  let target = $state(REACH_EVERY_PERSON);
  let saving = $state(false);
  let error = $state<string | null>(null);

  function start() {
    target = staffReach;
    error = null;
    open = true;
  }

  async function save() {
    if (saving || target === staffReach) return;
    saving = true;
    error = null;
    try {
      await setStaffReach({ teamId, request: { staffReach: target } });
      open = false;
    } catch (err) {
      error = describeSubmitError(
        err,
        "Could not change the setting. Try again.",
        teamProblemMessages()
      );
    } finally {
      saving = false;
    }
  }
</script>

<p class="text-sm" data-testid="staff-reach">
  {#if narrows}
    Staff see only the people in their groups.
  {:else}
    Staff see every person the team follows.
  {/if}
  <span class="text-muted-foreground">Each site still decides which staff can see it.</span>
  <Button variant="link" size="inline" onclick={start}>Change</Button>
</p>

<Dialog.Root bind:open>
  <Dialog.Content class="sm:max-w-lg">
    <form
      class="space-y-5"
      onsubmit={(e) => {
        e.preventDefault();
        void save();
      }}
    >
      <Dialog.Header>
        <Dialog.Title id={`${uid}-title`}>Which people the staff see</Dialog.Title>
        <Dialog.Description>
          Each site still decides which staff of the team can see it.
        </Dialog.Description>
      </Dialog.Header>
      <RadioGroup.Root
        bind:value={target}
        aria-labelledby={`${uid}-title`}
        class="gap-2"
        disabled={saving}
      >
        <RadioGroup.Card value={REACH_EVERY_PERSON}>
          <span class="text-sm font-medium">Staff see every person the team follows</span>
          <span class="text-xs text-muted-foreground">
            Groups do not change what the staff see.
          </span>
        </RadioGroup.Card>
        <RadioGroup.Card value={REACH_THEIR_GROUPS}>
          <span class="text-sm font-medium">Staff see only the people in their groups</span>
          <span class="text-xs text-muted-foreground">
            A staff member sees a person through the team only when they are both in one group.
          </span>
        </RadioGroup.Card>
      </RadioGroup.Root>
      {#if target !== staffReach}
        <div class="space-y-1 text-sm" role="status">
          {#if target === REACH_THEIR_GROUPS}
            <p>
              {#if accessesOutsideGroups > 0}
                {plural(accessesOutsideGroups, [
                  "Staff lose # access through the team to a person that they are not in a group with.",
                  "Staff lose # accesses through the team to people that they are not in a group with.",
                ])}
              {:else}
                No staff member loses access through the team now.
              {/if}
            </p>
            <p class="text-muted-foreground">
              A new staff member sees no one through the team until you add them to a group.
            </p>
          {:else}
            <p>Staff see every person that the team follows again, as each site allows.</p>
          {/if}
        </div>
      {/if}
      {#if error}
        <p class="text-sm text-destructive" role="alert">{error}</p>
      {/if}
      <Dialog.Footer>
        <Button type="button" variant="ghost" disabled={saving} onclick={() => (open = false)}>
          Cancel
        </Button>
        <Button type="submit" disabled={saving || target === staffReach}>
          {#if saving}
            <Loader2 class="animate-spin" aria-hidden="true" />
          {/if}
          Change setting
        </Button>
      </Dialog.Footer>
    </form>
  </Dialog.Content>
</Dialog.Root>
