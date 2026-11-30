<!--
  An owner's answer to a proposal: Accept and Decline. Whether the proposal can be accepted now is the API's
  (`canAccept`); when it cannot, Accept is disabled and the reason is beside it. Decline stays.
-->
<script lang="ts">
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import type { GoalView } from "@nocturne/api-client";
  import { acceptGoal, declineGoal } from "#lib/api/generated/goals.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { afterGoalWrite } from "./after-write.js";
  import { cannotAcceptLine, goalRefusals } from "./goal-editor-phrases.svelte.js";

  interface Props {
    goal: GoalView;
    onaccepted?: (goal: GoalView) => void;
  }

  const { goal, onaccepted }: Props = $props();

  let busy = $state<"accept" | "decline" | null>(null);
  let failure = $state<string | null>(null);

  async function answer(kind: "accept" | "decline") {
    if (busy) return;
    busy = kind;
    failure = null;
    try {
      const answered = kind === "accept" ? await acceptGoal(goal.id) : await declineGoal(goal.id);
      await afterGoalWrite();
      if (kind === "accept") onaccepted?.(answered);
    } catch (err) {
      failure = describeSubmitError(
        err,
        kind === "accept" ? "Could not accept the proposal. Try again." : "Could not decline the proposal. Try again.",
        goalRefusals(true)
      );
    }
    busy = null;
  }
</script>

<div class="flex shrink-0 flex-col gap-2 sm:items-end" data-testid="goal-proposal-answer">
  <div class="flex gap-2">
    <Button variant="outline" disabled={busy !== null} onclick={() => answer("decline")}>
      {#if busy === "decline"}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
      {/if}
      Decline
    </Button>
    <Button
      disabled={busy !== null || !goal.canAccept}
      aria-describedby={goal.canAccept ? undefined : `goal-cannot-accept-${goal.id}`}
      onclick={() => answer("accept")}
    >
      {#if busy === "accept"}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
      {/if}
      Accept
    </Button>
  </div>
  {#if !goal.canAccept}
    <p id="goal-cannot-accept-{goal.id}" class="text-xs text-muted-foreground" data-testid="goal-cannot-accept">
      {cannotAcceptLine(goal)}
    </p>
  {/if}
  {#if failure}
    <p class="text-sm text-destructive" role="alert">{failure}</p>
  {/if}
</div>
