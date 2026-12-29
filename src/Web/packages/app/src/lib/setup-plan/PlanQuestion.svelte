<script lang="ts">
  import { onMount, tick } from "svelte";
  import ListChecks from "@lucide/svelte/icons/list-checks";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import type { PlanProductId } from "#lib/constants/setup-plan.js";
  import { guidePlan } from "./guide-plan.svelte.js";
  import { marksInSetup, planProductName, type PlanStage } from "./plan-meaning.svelte.js";

  interface Props {
    stage: PlanStage;
    /** The viewer owns the site. Nobody else is asked, or sees that there is a plan. */
    owner: boolean;
  }

  const { stage, owner }: Props = $props();

  onMount(() => guidePlan.restore());

  const asked = $derived(owner ? guidePlan.asked : null);
  const inUse = $derived(owner && [...guidePlan.accepted].some((id) => marksInSetup(id, stage)));
  const marked = $derived((asked ?? []).filter((id) => marksInSetup(id, stage)));
  const later = $derived((asked ?? []).filter((id) => !marksInSetup(id, stage)));

  let status = $state<HTMLElement>();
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

{#snippet products(ids: PlanProductId[])}
  <dd class="mt-1.5">
    <ul class="flex flex-wrap gap-1.5">
      {#each ids as id (id)}
        <li><Badge variant="secondary">{planProductName(id)}</Badge></li>
      {/each}
    </ul>
  </dd>
{/snippet}

{#if asked}
  <Card.Root size="flush" class="@container" data-testid="plan-question">
    <section class="flex flex-col gap-4 p-5 @xl:p-6" aria-labelledby="plan-question-title">
      <div class="flex items-start gap-3">
        <ListChecks class="mt-0.5 h-5 w-5 shrink-0 text-primary" aria-hidden="true" />
        <div class="flex flex-col gap-1">
          <h2 id="plan-question-title" class="text-lg font-semibold">
            {#if marked.length > 0}
              Use the plan from your link?
            {:else}
              This setup has no step for your plan
            {/if}
          </h2>
          <p class="text-sm text-muted-foreground">
            {#if marked.length > 0}
              You opened a link with a plan from the setup guide. Use it only if the plan is yours.
            {:else}
              You opened a link with a plan from the setup guide. Go back to the guide for these.
            {/if}
          </p>
        </div>
      </div>
      <dl class="flex flex-col gap-3 text-sm">
        {#if marked.length > 0}
          <div>
            <dt class="text-muted-foreground">Nocturne marks these in the setup</dt>
            {@render products(marked)}
          </div>
        {/if}
        {#if later.length > 0}
          <div>
            <dt class="text-muted-foreground">
              {#if marked.length > 0}
                This setup has no step for these
              {:else}
                In the plan
              {/if}
            </dt>
            {@render products(later)}
          </div>
        {/if}
      </dl>
      {#if marked.length > 0}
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
{:else if inUse}
  <div class="flex flex-wrap items-center gap-x-3 gap-y-1 text-sm" data-testid="plan-in-use">
    <p bind:this={status} tabindex="-1" class="text-muted-foreground outline-none">
      Your plan from the setup guide is marked in this setup.
    </p>
    <Button variant="link-underlined" size="inline" onclick={decline}>Remove the plan</Button>
  </div>
{:else if answer === "not-used"}
  <p bind:this={status} tabindex="-1" class="text-sm text-muted-foreground outline-none">
    Nocturne does not use the plan.
  </p>
{/if}
