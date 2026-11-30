<!--
  The side sheet that writes a goal, or the next step of one. An owner of the site sets the goal; any other reader
  proposes it, and it waits for an owner.
-->
<script lang="ts">
  import type { GoalView } from "@nocturne/api-client";
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import GoalEditorForm from "./GoalEditorForm.svelte";

  interface Props {
    open: boolean;
    /** An owner sets a goal, in force at once; any other reader proposes one. */
    isOwner: boolean;
    /** The site's goals: a fact with a goal in force takes no new goal, only that goal's next step. */
    goals: GoalView[];
    /** The goal the editor writes the next step of; none for a new goal. */
    follows?: GoalView | null;
    onsaved?: (goal: GoalView) => void;
  }

  let { open = $bindable(), isOwner, goals, follows = null, onsaved }: Props = $props();

  const title = $derived.by(() => {
    if (follows) return isOwner ? "Set the next step" : "Propose the next step";
    return isOwner ? "Add a goal" : "Propose a goal";
  });
  const action = $derived.by(() => {
    if (follows) return title;
    return isOwner ? "Set goal" : "Propose goal";
  });
</script>

<Sheet.Root bind:open>
  <Sheet.Content side="right" class="w-full gap-0 overflow-y-auto sm:max-w-md" data-testid="goal-editor">
    <Sheet.Header class="border-b">
      <Sheet.Title>{title}</Sheet.Title>
      <Sheet.Description>A goal compares one measure with a value, over a number of days.</Sheet.Description>
    </Sheet.Header>
    <GoalEditorForm
      {isOwner}
      {goals}
      {follows}
      {action}
      onsaved={(goal) => {
        open = false;
        onsaved?.(goal);
      }}
      oncancel={() => (open = false)}
    />
  </Sheet.Content>
</Sheet.Root>
