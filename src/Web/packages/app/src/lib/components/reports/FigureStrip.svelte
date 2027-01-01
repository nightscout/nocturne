<script lang="ts">
  import { Card } from "#lib/components/ui/card/index.js";
  import GoalPin from "#lib/components/goals/GoalPin.svelte";
  import { goalHref } from "#lib/components/goals/goal-link.js";
  import type { PercentFigure } from "@nocturne/ui/percent";
  import type { PinnedGoal } from "#lib/components/goals/goal-phrases.svelte.js";

  export interface Figure {
    label: string;
    /** Text, or a formatted percentage whose sign is set small beside its number. */
    value: string | PercentFigure;
    unit?: string;
    /** A reference or caption under the figure, e.g. a consensus target. */
    note?: string;
    /** A second caption line under the note, e.g. a breakdown of the figure. */
    detail?: string;
    /**
     * The goal in force on the figure, pinned against its scale; the note says the same in words. A
     * saved goal's pin and note open the goal.
     */
    pin?: PinnedGoal;
    /** What a screen reader says in place of a value that is only a placeholder mark. */
    valueLabel?: string;
  }

  interface Props {
    figures: Figure[];
    class?: string;
  }

  let { figures, class: className = "" }: Props = $props();

  // The rules are the grid's 1px gaps over a border-coloured backing. Every row must be full,
  // or an empty cell shows as a solid block of rule colour.
  const COLUMNS: Record<number, string> = {
    1: "grid-cols-1",
    2: "grid-cols-2",
    3: "grid-cols-1 @md:grid-cols-3 print:grid-cols-3",
    4: "grid-cols-2 @3xl:grid-cols-4 print:grid-cols-4",
    5: "grid-cols-2 @3xl:grid-cols-5 print:grid-cols-5 [&>*:last-child]:col-span-2 @3xl:[&>*:last-child]:col-span-1 print:[&>*:last-child]:col-span-1",
    6: "grid-cols-2 @lg:grid-cols-3 @3xl:grid-cols-6 print:grid-cols-6",
  };
  const columns = $derived(COLUMNS[figures.length] ?? COLUMNS[6]);
</script>

<Card size="flush" class="@container {className}">
  <dl class="m-0 grid gap-px bg-border {columns}">
    {#each figures as figure (figure.label)}
      {@const text = typeof figure.value === "string" ? figure.value : figure.value.text}
      {@const unit = typeof figure.value === "string" ? figure.unit : figure.value.sign}
      <div class="bg-card px-4 py-3">
        <dt class="text-xs text-muted-foreground">{figure.label}</dt>
        <dd class="m-0 mt-1 flex flex-wrap items-baseline gap-x-1">
          <span
            class="text-xl font-semibold tabular-nums whitespace-nowrap"
            role={figure.valueLabel ? "img" : undefined}
            aria-label={figure.valueLabel}
          >
            {text}
          </span>
          {#if unit}
            <span class="text-xs text-muted-foreground">{unit}</span>
          {/if}
        </dd>
        {#if figure.pin?.id}
          <!-- The note and the pin open the goal on the Goals page. -->
          <!-- eslint-disable svelte/no-navigation-without-resolve -- goalHref resolves the route and adds its query -->
          <a
            href={goalHref(figure.pin.id)}
            class="group -mx-1 block rounded-sm px-1 focus-visible:outline-hidden hover:bg-accent/50 focus-visible:ring-3 focus-visible:ring-ring"
            data-testid="figure-goal-link"
          >
            {#if figure.note}
              <span
                class="mt-0.5 block text-2xs text-muted-foreground underline-offset-2 group-hover:underline"
                data-testid="figure-note"
              >
                {figure.note}
              </span>
            {/if}
            <GoalPin goal={figure.pin} decorative size="sm" class="mt-1" />
          </a>
          <!-- eslint-enable svelte/no-navigation-without-resolve -->
          {#if figure.detail}
            <p class="text-2xs text-muted-foreground">{figure.detail}</p>
          {/if}
        {:else}
          {#if figure.note}
            <p class="mt-0.5 text-2xs text-muted-foreground" data-testid="figure-note">
              {figure.note}
            </p>
          {/if}
          {#if figure.detail}
            <p class="text-2xs text-muted-foreground">{figure.detail}</p>
          {/if}
          {#if figure.pin}
            <GoalPin goal={figure.pin} decorative size="sm" class="mt-1" />
          {/if}
        {/if}
      </div>
    {/each}
  </dl>
</Card>
