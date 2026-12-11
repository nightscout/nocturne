<!--
  How many of a person's goals are met, of the goals that were judged. A goal with no judgement is counted apart, with
  the dashed mark the goal pin uses for it. Plain text: a missed goal is not an alarm.
-->
<script lang="ts">
  import CircleDashed from "@lucide/svelte/icons/circle-dashed";
  import type { TenantOverviewGoals } from "@nocturne/api-client";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { formatNumber } from "#lib/utils/formatting.js";
  import NoFigure from "./NoFigure.svelte";
  import {
    goalsCount,
    goalsCountLabel,
    notJudgedLabel,
    ownDaysNote,
  } from "./person-goals.svelte.js";

  interface Props {
    goals: TenantOverviewGoals | undefined | null;
    /** Writes the goals with no judgement in words, where the cell has the room. */
    spelled?: boolean;
    /**
     * Beside the figures of a review period: says that each goal is judged over its own days, not
     * that period.
     */
    besidePeriod?: boolean;
    class?: string;
  }

  const { goals, spelled = false, besidePeriod = false, class: className = "" }: Props = $props();

  const count = $derived(goalsCount(goals));
</script>

<span
  class="inline-flex items-center gap-1.5 text-sm {className}"
  data-testid="goals-count"
  data-kind={count.kind}
>
  {#if count.kind === "loading"}
    <Skeleton class="h-4 w-10" />
    <span class="sr-only">Loading goals</span>
  {:else if count.kind === "failed"}
    <span class="text-muted-foreground" title="The goals did not load."><NoFigure /></span>
  {:else if count.kind === "none"}
    <span class="text-xs text-muted-foreground">None set</span>
  {:else if count.kind === "not-judged"}
    <span class="text-xs text-muted-foreground" title={notJudgedLabel(count.notJudged)}
      >Not judged</span
    >
  {:else if count.kind === "counted"}
    <span
      class="tabular-nums"
      role="img"
      aria-label={besidePeriod
        ? `${goalsCountLabel(count)} ${ownDaysNote()}`
        : goalsCountLabel(count)}
      title={besidePeriod ? ownDaysNote() : undefined}
    >
      {formatNumber(count.met)} of {formatNumber(count.judged)}
    </span>
    {#if count.notJudged > 0}
      <span
        class="inline-flex items-center gap-0.5 text-xs text-muted-foreground tabular-nums"
        title={spelled ? undefined : notJudgedLabel(count.notJudged)}
        aria-hidden="true"
        data-testid="goals-not-judged"
      >
        <CircleDashed class="size-3 shrink-0 stroke-3" />
        {spelled ? notJudgedLabel(count.notJudged) : formatNumber(count.notJudged)}
      </span>
    {/if}
  {/if}
</span>
