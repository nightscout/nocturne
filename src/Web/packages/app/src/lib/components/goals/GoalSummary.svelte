<!--
  One goal in a few lines: the measure, its figure, the pin, the terms and the status. The Goals strip, the dashboard
  widget and the person panel all show a goal this way. Phrasing content only, so it can sit inside a button or a link.
  Whether the goal is met, its distance and its change are the API's.
-->
<script lang="ts">
  import CircleDashed from "@lucide/svelte/icons/circle-dashed";
  import type { GoalView } from "@nocturne/api-client";
  import GoalPin from "./GoalPin.svelte";
  import {
    figureParts,
    measureName,
    pinHead,
    reachedLine,
    statusDetail,
    statusLine,
    termsLine,
  } from "./goal-phrases.svelte.js";

  interface Props {
    goal: GoalView;
    /** `sm` for a dense list, where the figure is smaller. */
    size?: "md" | "sm";
    /** False where the list states once why no goal has progress. */
    showStatus?: boolean;
  }

  const { goal, size = "md", showStatus = true }: Props = $props();

  const value = $derived(goal.progress?.value);
  const figure = $derived(value == null ? null : figureParts(goal, value));
  const head = $derived(pinHead(goal));
  const status = $derived(statusLine(goal));
  const detail = $derived([reachedLine(goal), statusDetail(goal)].filter(Boolean).join(" "));
</script>

<span class="flex min-w-0 flex-col gap-1 text-left" data-testid="goal-summary">
  <span class="line-clamp-2 text-xs text-muted-foreground" data-testid="goal-measure-name">
    {measureName(goal)}
  </span>
  <span class="flex items-baseline gap-1 {size === 'sm' ? 'min-h-6' : 'min-h-7'}">
    {#if figure}
      <span
        class="font-semibold tabular-nums {size === 'sm' ? 'text-lg' : 'text-xl'}"
        data-testid="goal-figure"
      >
        {figure.value}
      </span>
      <span class="text-xs text-muted-foreground">{figure.unit}</span>
    {:else}
      <span class="text-xl font-semibold text-muted-foreground" aria-hidden="true">-</span>
    {/if}
  </span>
  <GoalPin {goal} decorative size={size === "sm" ? "sm" : "md"} />
  <span class="flex items-start gap-1.5 text-xs font-medium" data-testid="goal-terms">
    {#if head !== "dashed"}
      <span
        class="mt-0.5 size-2.5 shrink-0 rounded-full border-2 border-foreground
          {head === 'filled' ? 'bg-foreground forced-colors:bg-system-text' : 'bg-background'}"
        aria-hidden="true"
      ></span>
    {:else}
      <CircleDashed class="mt-0.5 size-2.5 shrink-0 stroke-3" aria-hidden="true" />
    {/if}
    {termsLine(goal)}
  </span>
  {#if showStatus && status}
    <!-- The compact line leaves out the period it compares with; a screen reader gets the whole sentence. -->
    <span
      class="text-xs text-pretty text-muted-foreground"
      data-testid="goal-standing"
      title={detail}
      aria-hidden="true"
    >
      {status}
    </span>
    <span class="sr-only">{detail}</span>
  {/if}
</span>
