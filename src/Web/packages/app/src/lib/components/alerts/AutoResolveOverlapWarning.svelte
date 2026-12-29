<script lang="ts">
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { untrack } from "svelte";
  import { Debounced } from "runed";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { checkAutoResolveOverlap } from "#lib/api/generated/alertRules.generated.remote.js";
  import { stripEditorFields, type ConditionNode } from "./types";

  interface Props {
    firingCondition: ConditionNode;
    resolveCondition: ConditionNode;
    /** Whether a suggestion is on its way. */
    suggesting: boolean;
    onSuggest: () => void;
  }

  let { firingCondition, resolveCondition, suggesting, onSuggest }: Props = $props();

  const pair = $derived(
    JSON.stringify({
      condition: stripEditorFields(firingCondition),
      autoResolve: stripEditorFields(resolveCondition),
    })
  );
  // One question once the person stops editing, not one per keystroke.
  const settled = new Debounced(() => pair, 400);

  let overlapping = $state<string | null>(null);
  let asked = 0;

  $effect(() => {
    const question = settled.current;
    const ask = ++asked;
    // Untracked for the reason ForecastOffWarning gives.
    void untrack(() => checkAutoResolveOverlap(JSON.parse(question))).then(
      (answer) => {
        if (ask === asked) overlapping = answer.overlaps ? question : null;
      },
      () => {
        if (ask === asked) overlapping = null;
      }
    );
  });
</script>

{#if overlapping === pair}
  <Alert.Root variant="warning" data-testid="auto-resolve-overlap">
    <TriangleAlert />
    <Alert.Description>
      <p>
        The closing condition can be true at the same time as the conditions of the alert. The alert
        can then close as soon as it starts.
      </p>
      <Button type="button" variant="outline" size="sm" onclick={onSuggest} disabled={suggesting}>
        Use the suggested condition
      </Button>
    </Alert.Description>
  </Alert.Root>
{/if}
