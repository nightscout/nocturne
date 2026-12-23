<script lang="ts">
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmRequest, ConfirmRequestDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import Wand2 from "@lucide/svelte/icons/wand-sparkles";
  import RuleBuilder from "./RuleBuilder.svelte";
  import { defaultPayload, ensureCompositeRoot, type ConditionNode } from "./types";
  import { toast } from "svelte-sonner";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { oppositeCondition } from "./oppositeCondition.js";
  import AutoResolveOverlapWarning from "./AutoResolveOverlapWarning.svelte";

  interface AvailableRule {
    id: string;
    name: string;
  }

  interface Props {
    enabled: boolean;
    /**
     * The auto-resolve tree. The inline rule builder edits at the group level, so this is always a
     * composite when present.
     */
    condition: ConditionNode | null;
    /** The firing tree, used by Suggest to derive a starting inverse. */
    firingCondition: ConditionNode | null;
    availableRules?: AvailableRule[];
    /** Whether the reader can change the rule. */
    canEdit: boolean;
  }

  let {
    enabled = $bindable(),
    condition = $bindable(),
    firingCondition,
    availableRules = [],
    canEdit,
  }: Props = $props();

  function onToggle(next: boolean): void {
    enabled = next;
    if (next && condition === null) {
      condition = ensureCompositeRoot(defaultPayload("threshold"));
    }
  }

  let suggesting = $state(false);

  const request = new ConfirmRequest();

  async function applySuggestion(): Promise<void> {
    const replaces = enabled && (condition?.composite?.conditions.length ?? 0) > 0;
    if (
      replaces &&
      !(await request.ask({
        title: "Replace the conditions with the suggestion?",
        confirmLabel: "Replace",
      }))
    )
      return;
    suggesting = true;
    const asked = JSON.stringify(firingCondition);
    try {
      const suggested = await oppositeCondition(firingCondition);
      // The conditions changed while the answer was on its way: it is the opposite of others.
      if (JSON.stringify(firingCondition) !== asked) return;
      if (!suggested) {
        toast.message("These conditions have no opposite. Add a closing condition yourself.");
        return;
      }
      condition = suggested;
      enabled = true;
    } catch (e) {
      toast.error(describeSubmitError(e, "Could not get a suggestion. Try again."));
    } finally {
      suggesting = false;
    }
  }
</script>

<div class="space-y-3">
  <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
    <div class="min-w-48 flex-1">
      <Label for="auto-resolve-enabled" variant="option">
        Close the alert automatically when a condition is true, also while its own conditions are
        still true.
      </Label>
    </div>
    <div class="flex shrink-0 items-center gap-2">
      <Button
        type="button"
        variant="outline"
        size="sm"
        onclick={applySuggestion}
        disabled={!firingCondition || suggesting}
        title="Start from the opposite of the alert's conditions"
      >
        <Wand2 class="h-3.5 w-3.5 mr-2" /> Suggest
      </Button>
      <Switch id="auto-resolve-enabled" checked={enabled} onCheckedChange={onToggle} />
    </div>
  </div>

  {#if enabled && condition !== null}
    {#if canEdit && firingCondition}
      <AutoResolveOverlapWarning
        {firingCondition}
        resolveCondition={condition}
        {suggesting}
        onSuggest={applySuggestion}
      />
    {/if}
    <RuleBuilder bind:node={condition} {availableRules} purpose="resolve" />
  {:else if enabled}
    <p class="text-sm text-muted-foreground">
      {#if canEdit}
        Add a condition that signals when the alert resolves.
      {:else}
        Auto-resolve is on, but it has no condition.
      {/if}
    </p>
  {/if}
</div>

<ConfirmRequestDialog {request} />
