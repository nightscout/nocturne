<!--
  An owner's answer to a proposal: Accept and Decline. Whether the proposal can be accepted now, and why not, is the
  API's (`cannotAccept`); when it cannot, Accept is disabled and the reason is beside it. Decline stays. Accepting the
  next step of a goal ends that goal, so it asks first, as Retire does.
-->
<script lang="ts">
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import type { GoalView } from "@nocturne/api-client";
  import { acceptGoal, declineGoal } from "#lib/api/generated/goals.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { cannotAcceptLine, goalRefusals } from "./goal-editor-phrases.svelte.js";
  import { acceptStepLine, goalRule, measureName } from "./goal-phrases.svelte.js";

  interface Props {
    goal: GoalView;
    onaccepted?: (goal: GoalView) => void;
  }

  const { goal, onaccepted }: Props = $props();

  let busy = $state<"accept" | "decline" | null>(null);
  let failure = $state<string | null>(null);
  /** The confirmation that accepting a next step asks for is open. */
  let confirming = $state(false);

  const refusal = $derived(cannotAcceptLine(goal.cannotAccept));

  async function accept() {
    if (!goal.previousGoalId) {
      await answer("accept");
      return;
    }
    failure = null;
    confirming = true;
  }

  /**
   * The confirmation closes before the accept runs: the accept takes this proposal off the page,
   * and this component with it, and a dialog must not be open then.
   */
  async function confirmed() {
    confirming = false;
    await answer("accept");
  }

  async function answer(kind: "accept" | "decline") {
    if (busy) return;
    busy = kind;
    failure = null;
    try {
      const answered = kind === "accept" ? await acceptGoal(goal.id) : await declineGoal(goal.id);
      if (kind === "accept") onaccepted?.(answered);
    } catch (err) {
      failure = describeSubmitError(
        err,
        kind === "accept"
          ? "Could not accept the proposal. Try again."
          : "Could not decline the proposal. Try again.",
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
      disabled={busy !== null || refusal !== null}
      aria-describedby={refusal ? `goal-cannot-accept-${goal.id}` : undefined}
      onclick={accept}
    >
      {#if busy === "accept"}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
      {/if}
      Accept
    </Button>
  </div>
  {#if refusal}
    <p
      id="goal-cannot-accept-{goal.id}"
      class="text-xs text-muted-foreground"
      data-testid="goal-cannot-accept"
    >
      {refusal}
    </p>
  {/if}
  {#if failure}
    <p class="text-sm text-destructive" role="alert">{failure}</p>
  {/if}
</div>

<ConfirmDialog
  open={confirming}
  onOpenChange={(open) => (confirming = open)}
  title="Accept this next step?"
  confirmLabel="Accept"
  onConfirm={confirmed}
>
  {#snippet description()}
    {measureName(goal)}: {goalRule(goal)}. {acceptStepLine(goal)}
  {/snippet}
</ConfirmDialog>
