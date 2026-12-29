<script lang="ts">
  import { onMount, tick, type Snippet } from "svelte";
  import ListChecks from "@lucide/svelte/icons/list-checks";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { guidePlan } from "./guide-plan.svelte.js";
  import type { PlanStage } from "./plan-meaning.svelte.js";
  import { planParts } from "./plan-marks.js";
  import PlanProducts from "./PlanProducts.svelte";

  interface Props {
    stage: PlanStage;
    /** The viewer owns the site. Nobody else is asked, or sees that there is a plan. */
    owner: boolean;
    /** The connected sources, where the page has them without a request of its own. */
    connected?: ReadonlySet<string>;
    /** What is left of a plan in use. */
    inUse: Snippet;
    /** The page itself. The question takes its place, so an answer moves nothing under a finger. */
    children: Snippet;
  }

  const { stage, owner, connected = new Set(), inUse, children }: Props = $props();

  onMount(() => {
    guidePlan.restore();
    delete document.documentElement.dataset.planHeld;
  });

  const asked = $derived(owner ? guidePlan.asked : null);
  const parts = $derived(planParts(asked ?? [], stage, connected));

  let status = $state<HTMLElement>();
  let title = $state<HTMLElement>();
  let shown = false;

  // A link opened later, or an account just made, puts the question where the person was at work.
  $effect(() => {
    if (asked && shown) title?.focus();
    shown = true;
  });
  let answer = $state<"used" | "not-used" | null>(null);

  /** The button that was pressed goes away, so the focus moves to what the answer did. */
  async function settle(next: typeof answer) {
    answer = next;
    await tick();
    status?.focus();
  }

  function use() {
    guidePlan.accept();
    void settle("used");
  }

  function decline() {
    guidePlan.discard();
    void settle("not-used");
  }
</script>

{#if asked}
  <Card.Root size="flush" class="@container" data-testid="plan-question">
    <section class="flex flex-col gap-4 p-5 @xl:p-6" aria-labelledby="plan-question-title">
      <div class="flex items-start gap-3">
        <ListChecks class="mt-0.5 h-5 w-5 shrink-0 text-primary" aria-hidden="true" />
        <div class="flex flex-col gap-1">
          <h2
            bind:this={title}
            id="plan-question-title"
            tabindex="-1"
            class="text-lg font-semibold outline-none"
          >
            {#if parts.marked.length > 0}
              Use the plan from your link?
            {:else}
              This setup has no step for your plan
            {/if}
          </h2>
          <p class="text-sm text-muted-foreground">
            You opened a link with a plan from the setup guide.
            {#if parts.marked.length > 0}
              Use it only if the plan is yours.
            {/if}
          </p>
        </div>
      </div>
      <div class="flex flex-col gap-3 text-sm">
        {#if parts.marked.length > 0}
          <div class="flex flex-col gap-1.5">
            <p class="text-muted-foreground">
              {#if stage === "core"}
                Nocturne marks these in the setup.
              {:else}
                Nocturne shows where to do these. It leaves out a source that is connected already.
              {/if}
            </p>
            <PlanProducts ids={parts.marked} />
          </div>
        {/if}
        {#if parts.connected.length > 0}
          <div class="flex flex-col gap-1.5">
            <p class="text-muted-foreground">These are connected already.</p>
            <PlanProducts ids={parts.connected} />
          </div>
        {/if}
        {#if parts.guide.length > 0}
          <div class="flex flex-col gap-1.5">
            <p class="text-muted-foreground">
              This setup has no step for these. Do these from the guide.
            </p>
            <PlanProducts ids={parts.guide} />
          </div>
        {/if}
      </div>
      {#if parts.marked.length > 0}
        <p class="text-sm text-muted-foreground">
          The plan connects nothing and shares nothing. It does not change your units, therapy
          settings or alerts.
        </p>
        <div class="flex flex-wrap gap-2">
          <Button onclick={use}>Use this plan</Button>
          <Button variant="outline" onclick={decline}>Do not use it</Button>
        </div>
      {:else}
        <Button variant="outline" class="self-start" onclick={decline}>Close</Button>
      {/if}
    </section>
  </Card.Root>
{:else if owner && guidePlan.accepted.size > 0}
  <div class="mb-6 flex flex-wrap items-center gap-x-3 gap-y-1 text-sm" data-testid="plan-in-use">
    <div
      bind:this={status}
      tabindex="-1"
      role="group"
      aria-label="Your plan"
      class="text-muted-foreground outline-none"
    >
      {@render inUse()}
    </div>
    <Button variant="link-underlined" size="inline" onclick={decline}>Remove the plan</Button>
  </div>
{:else if answer === "not-used"}
  <p bind:this={status} tabindex="-1" class="mb-6 text-sm text-muted-foreground outline-none">
    Nocturne does not use the plan.
  </p>
{/if}
<div class:hidden={asked} data-plan-rest={owner || undefined}>
  {@render children()}
</div>
