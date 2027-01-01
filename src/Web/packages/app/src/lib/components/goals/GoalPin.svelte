<!--
  A goal's figure as a bar, with the goal as a pin on it. The fill takes the fact's own colour; the pin is always
  foreground ink. Its head is filled when the goal is met, hollow when it is not, and dashed when the page states no
  judgement (a proposal, too little data, no access), so a missed goal never reads as an alarm.
-->
<script lang="ts">
  import CircleDashed from "@lucide/svelte/icons/circle-dashed";
  import { GoalOutcome } from "@nocturne/api-client";
  import { textureBackground } from "@nocturne/charts/core";
  import { pinHead, pinLabel, type PinnedGoal } from "./goal-phrases.svelte.js";

  interface Props {
    goal: PinnedGoal;
    /** The words beside the pin say the same, so it has no label of its own: a cell of the strip. */
    decorative?: boolean;
    /** `sm` for a row of a dense list. */
    size?: "md" | "sm";
    class?: string;
  }

  const { goal, decorative = false, size = "md", class: className = "" }: Props = $props();

  /**
   * A place along the bar, as a percent of the fact's scale; null for a fact the API gives no
   * scale.
   */
  const along = (value: number) =>
    goal.scaleMax ? Math.min(Math.max((value / goal.scaleMax) * 100, 0), 100) : null;

  const value = $derived(goal.progress?.value);
  const filled = $derived(value == null ? null : along(value));
  const pinned = $derived(along(goal.value));
  const head = $derived(pinHead(goal));
  const hatch = $derived(
    goal.progress?.outcome === GoalOutcome.TooLittleData ? textureBackground("limited-data") : null
  );
  /** The fact's own colour; a fact with none is drawn in muted ink. */
  const fill = $derived(goal.color ? `var(--${goal.color})` : undefined);
</script>

<span
  role={decorative ? undefined : "img"}
  aria-label={decorative ? undefined : pinLabel(goal)}
  aria-hidden={decorative ? "true" : undefined}
  class="relative block w-full {size === 'sm' ? 'h-4' : 'h-5'} {className}"
  data-testid="goal-pin"
  data-head={head}
>
  <span
    class="absolute inset-x-0 top-1/2 block h-2 -translate-y-1/2 overflow-hidden rounded-full bg-muted forced-colors:border
      {size === 'sm' ? 'mt-0.5' : 'mt-1'}"
  >
    {#if filled != null}
      <span
        class="block h-full w-(--along) rounded-full color-key bg-(image:--hatch) bg-size-(--hatch-size)
          {fill ? 'bg-(--fill)' : 'bg-muted-foreground/45 forced-colors:bg-system-text/40'}"
        style:--along="{filled}%"
        style:--fill={fill}
        style:--hatch={hatch?.image ?? "none"}
        style:--hatch-size={hatch?.size ?? "auto"}
        data-testid="goal-pin-fill"
      ></span>
    {/if}
  </span>
  {#if pinned != null}
    <span
      class="absolute inset-y-0 left-(--along) flex -translate-x-1/2 flex-col items-center"
      style:--along="{pinned}%"
      aria-hidden="true"
      data-testid="goal-pin-mark"
    >
      {#if head !== "dashed"}
        <span
          class="shrink-0 rounded-full border-2 border-foreground {size === 'sm'
            ? 'size-2.5'
            : 'size-3'}
            {head === 'filled' ? 'bg-foreground forced-colors:bg-system-text' : 'bg-background'}"
        ></span>
      {:else}
        <span
          class="flex shrink-0 rounded-full bg-background {size === 'sm' ? 'size-2.5' : 'size-3'}"
        >
          <CircleDashed class="size-full stroke-3" />
        </span>
      {/if}
      <span class="w-0.5 flex-1 bg-foreground forced-colors:bg-system-text"></span>
    </span>
  {/if}
</span>
