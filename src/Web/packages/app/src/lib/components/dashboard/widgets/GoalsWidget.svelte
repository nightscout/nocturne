<!--
  The person's goals in force, one at a time. It moves only when the reader moves it: the arrows, the dots, the arrow
  keys, or a swipe. It never moves on its own. Each goal opens on the Goals page. Only a signed-in reader with
  `reports.read` reads goals: the API refuses share and guest links.
-->
<script lang="ts">
  import { fly } from "svelte/transition";
  import { prefersReducedMotion } from "svelte/motion";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import ChevronLeft from "@lucide/svelte/icons/chevron-left";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import { GoalState } from "@nocturne/api-client";
  import { Key } from "@nocturne/ui/keys";
  import { getGoals } from "#lib/api/generated/goals.generated.remote.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import GoalSummary from "#lib/components/goals/GoalSummary.svelte";
  import { goalHref } from "#lib/components/goals/goal-link.js";
  import { measureName } from "#lib/components/goals/goal-phrases.svelte.js";
  import { formatNumber } from "#lib/utils/formatting.js";
  import WidgetCard from "./WidgetCard.svelte";
  import { step, swipeStep } from "./goals-carousel.js";

  const readsGoals = $derived(
    page.data.user != null && satisfiesScope(page.data.effectivePermissions ?? [], "reports.read")
  );
  const query = $derived(readsGoals ? getGoals() : undefined);
  const goals = $derived(
    (query?.current?.goals ?? []).filter((goal) => goal.state === GoalState.Active)
  );

  /** The shown goal, by id, so a refresh that reorders the goals keeps it. */
  let shownId = $state<string | null>(null);
  /** The direction of the last move, for the slide's entrance: 1 forward, -1 back. */
  let direction = $state(1);
  const index = $derived(
    Math.max(
      0,
      goals.findIndex((goal) => goal.id === shownId)
    )
  );
  const shown = $derived(goals[index]);
  const entrance = $derived({
    x: prefersReducedMotion.current ? 0 : direction * 12,
    duration: prefersReducedMotion.current ? 0 : 160,
  });

  function show(next: number, by: number) {
    if (goals.length === 0) return;
    direction = by;
    shownId = goals[next].id;
  }

  function move(by: number) {
    show(step(index, by, goals.length), by);
  }

  function onkeydown(event: KeyboardEvent) {
    if (event.key === Key.ArrowLeft) move(-1);
    else if (event.key === Key.ArrowRight) move(1);
    else return;
    event.preventDefault();
  }

  /** Where a touch or pen press started, for a swipe. */
  let pressedAt: number | null = null;
  /** A swipe ends on the link; the click that follows it does not open the goal. */
  let swiped = false;

  function onpointerdown(event: PointerEvent) {
    swiped = false;
    pressedAt = event.pointerType === "mouse" ? null : event.clientX;
  }

  function onpointerup(event: PointerEvent) {
    if (pressedAt === null) return;
    const by = swipeStep(event.clientX - pressedAt);
    pressedAt = null;
    if (by === 0) return;
    swiped = true;
    move(by);
  }

  function onclick(event: MouseEvent) {
    if (!swiped) return;
    swiped = false;
    event.preventDefault();
  }
</script>

<WidgetCard title="Goals">
  {#snippet subtitleSnippet()}
    {#if goals.length > 1}
      <div class="-mr-2 flex items-center gap-1">
        <Button
          variant="ghost-muted"
          size="icon-sm"
          aria-label="Previous goal"
          aria-controls="goals-widget-slide"
          onclick={() => move(-1)}
        >
          <ChevronLeft aria-hidden="true" />
        </Button>
        <span
          class="text-xs text-muted-foreground tabular-nums"
          data-testid="goals-widget-position"
        >
          {formatNumber(index + 1)} of {formatNumber(goals.length)}
        </span>
        <Button
          variant="ghost-muted"
          size="icon-sm"
          aria-label="Next goal"
          aria-controls="goals-widget-slide"
          onclick={() => move(1)}
        >
          <ChevronRight aria-hidden="true" />
        </Button>
      </div>
    {/if}
  {/snippet}

  {#if !readsGoals}
    <p class="text-xs text-muted-foreground" data-testid="goals-widget-unavailable">
      Goals are not available on this page.
    </p>
  {:else if query?.error && !query.current}
    <p class="text-xs text-muted-foreground" role="alert">Could not get the goals.</p>
  {:else if !query?.current}
    <div class="space-y-2" aria-hidden="true">
      <div class="h-4 w-32 animate-pulse rounded bg-muted"></div>
      <div class="h-7 w-20 animate-pulse rounded bg-muted"></div>
      <div class="h-2 w-full animate-pulse rounded bg-muted"></div>
    </div>
    <span class="sr-only">Loading goals</span>
  {:else if !shown}
    <div class="flex flex-col items-start gap-2" data-testid="goals-widget-empty">
      <p class="text-sm text-muted-foreground">No goals in force.</p>
      <a
        href={resolve("/(authenticated)/goals")}
        class="text-sm text-primary underline-offset-2 focus-visible:outline-hidden hover:underline focus-visible:ring-3 focus-visible:ring-ring"
      >
        Add a goal
      </a>
    </div>
  {:else}
    <!-- The arrow keys move between the goals, as the buttons do. -->
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <div
      class="flex flex-col gap-3"
      role="region"
      aria-roledescription={/* @wc-include */ "carousel"}
      aria-label="Goals"
      {onkeydown}
      data-testid="goals-widget"
    >
      <!-- A swipe moves between the goals, as the buttons do. -->
      <div
        id="goals-widget-slide"
        class="touch-pan-y"
        role="group"
        aria-roledescription={/* @wc-include */ "slide"}
        aria-label="{formatNumber(index + 1)} of {formatNumber(goals.length)}"
        aria-live="polite"
        {onpointerdown}
        {onpointerup}
        onpointercancel={() => (pressedAt = null)}
        data-testid="goals-widget-slide"
      >
        {#key shown.id}
          <!-- eslint-disable svelte/no-navigation-without-resolve -- goalHref resolves the route and adds its query -->
          <a
            href={goalHref(shown.id)}
            class="-m-2 block rounded-md p-2 focus-visible:outline-hidden select-none hover:bg-accent/50 focus-visible:ring-3 focus-visible:ring-ring"
            draggable="false"
            {onclick}
            in:fly={entrance}
            data-testid="goals-widget-link"
          >
            <GoalSummary goal={shown} size="sm" />
          </a>
          <!-- eslint-enable svelte/no-navigation-without-resolve -->
        {/key}
      </div>
      {#if goals.length > 1}
        <div class="flex flex-wrap justify-center gap-1" data-testid="goals-widget-dots">
          {#each goals as goal, at (goal.id)}
            <Button
              variant="subtle"
              size="icon-2xs"
              class="group"
              aria-label="Show goal {formatNumber(at + 1)}: {measureName(goal)}"
              aria-current={at === index ? "true" : undefined}
              aria-controls="goals-widget-slide"
              onclick={() => show(at, at < index ? -1 : 1)}
            >
              <span
                class="size-1.5 rounded-full transition-colors forced-colors:border motion-reduce:transition-none
                  {at === index
                  ? 'bg-foreground forced-colors:bg-system-text'
                  : 'bg-muted-foreground/40 group-hover:bg-muted-foreground'}"
              ></span>
            </Button>
          {/each}
        </div>
      {/if}
    </div>
  {/if}
</WidgetCard>
