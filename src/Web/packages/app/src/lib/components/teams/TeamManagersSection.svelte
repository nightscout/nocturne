<script lang="ts">
  import { tick } from "svelte";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { removeManager } from "#lib/api/generated/teams.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";
  import type { TeamManager } from "@nocturne/api-client";

  interface Props {
    teamId: string;
    teamName: string;
    /** The managers with their ids, which only a manager reads. */
    managers?: TeamManager[];
    /** The managers' names, for a member who is not a manager. */
    managerNames?: string[];
    callerId: string | undefined;
  }

  let { teamId, teamName, managers, managerNames = [], callerId }: Props = $props();

  const headingId = $props.id();

  let removingId = $state<string | null>(null);
  let error = $state<string | null>(null);

  async function remove(subjectId: string) {
    removingId = subjectId;
    error = null;
    try {
      await removeManager({ teamId, subjectId });
    } catch (err) {
      error = describeSubmitError(
        err,
        "Could not remove the manager. Try again.",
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
  <h2 id={headingId} tabindex="-1" class="text-lg font-semibold outline-none">Managers</h2>
  <p class="text-sm text-muted-foreground">
    A manager runs the team: invites managers and staff, changes groups and can delete the team. A
    manager sees no one's data.
  </p>
  {#if error}
    <p class="text-sm text-destructive" role="alert">{error}</p>
  {/if}
  <Card.Root size="flush">
    <ul class="divide-y">
      {#if managers}
        {#each managers as manager (manager.subjectId)}
          {@const isSelf = manager.subjectId === callerId}
          <li class="flex items-center justify-between gap-3 px-4 py-2 @md:px-6">
            <span class="flex min-w-0 items-center gap-2 py-1">
              <span class="truncate font-medium">{manager.displayName}</span>
              {#if isSelf}
                <Badge variant="secondary" size="sm">You</Badge>
              {/if}
            </span>
            {#if !isSelf}
              <ConfirmDialog
                title="Remove manager"
                confirmLabel="Remove manager"
                destructive
                onConfirm={() => remove(manager.subjectId ?? "")}
              >
                {#snippet trigger(props)}
                  <Button
                    {...props}
                    variant="ghost-destructive"
                    size="touch-sm"
                    aria-label={`Remove ${manager.displayName}`}
                    disabled={removingId !== null}
                  >
                    {#if removingId === manager.subjectId}
                      <Loader2 class="animate-spin" aria-hidden="true" />
                    {/if}
                    Remove
                  </Button>
                {/snippet}
                {#snippet description()}
                  Remove {manager.displayName} as a manager of {teamName}? They lose access to the
                  team. The links that they made stop working.
                {/snippet}
              </ConfirmDialog>
            {/if}
          </li>
        {/each}
      {:else}
        {#each managerNames as name, i (i)}
          <li class="px-4 py-3 @md:px-6"><span class="truncate font-medium">{name}</span></li>
        {/each}
      {/if}
    </ul>
  </Card.Root>
</section>
