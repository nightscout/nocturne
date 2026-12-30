<script lang="ts">
  import { SetupHubItemKey } from "#lib/api/index.js";
  import { setupHubItems } from "#lib/setup-hub/items.svelte.js";
  import { formatList } from "#lib/utils/formatting.js";
  import { planProductName } from "./plan-meaning.svelte.js";
  import { nextMark, ofKind, type PlanParts, type PlanSteps } from "./plan-marks.js";
  import PlanMoves from "./PlanMoves.svelte";

  const { parts, steps }: { parts: PlanParts; steps: PlanSteps } = $props();

  const next = $derived(nextMark(parts.marked, steps));

  /** Sharing and alerts by the name of their row in the setup list, a source by its own. */
  const names = $derived.by(() => {
    if (!next) return "";
    const rows = setupHubItems();
    return formatList([
      ...ofKind(next.ids, "migration", "source").map(planProductName),
      ...(ofKind(next.ids, "audience").length > 0 ? [rows[SetupHubItemKey.Sharing].title] : []),
      ...(ofKind(next.ids, "alert").length > 0 ? [rows[SetupHubItemKey.Alerts].title] : []),
    ]);
  });
</script>

{#if next?.at === "list"}
  In your plan: {names}, in the setup list after these steps.
{:else if next && next.step === steps.current}
  In your plan: {names}, in this step.
{:else if next}
  In your plan: {names}, in step {next.step + 1}.
{:else if parts.move.length + parts.guide.length === 0}
  This setup has nothing more to do from your plan.
{/if}
{#if parts.move.length > 0 && next?.at !== "step"}
  <PlanMoves ids={parts.move} />
{/if}
{#if !next && parts.guide.length > 0}
  Do these from the guide: {formatList(parts.guide.map(planProductName))}.
{/if}
