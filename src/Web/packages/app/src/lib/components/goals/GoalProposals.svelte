<!--
  The proposals that wait for an owner's answer, each as one line: who proposed it, the goal and when. `actions` is
  where a host puts what a reader can do with a proposal: an owner's answer. A reader given none sees that it waits.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import type { GoalView } from "@nocturne/api-client";
  import { Card } from "#lib/components/ui/card/index.js";
  import { proposalLine } from "./goal-phrases.svelte.js";

  interface Props {
    proposals: GoalView[];
    /** The reader's own subject, written as "You". */
    viewerId?: string;
    /** What the reader can do with a proposal, beside its line. */
    actions?: Snippet<[GoalView]>;
  }

  const { proposals, viewerId, actions }: Props = $props();
</script>

{#if proposals.length > 0}
  <ul class="space-y-3" aria-label="Proposed goals" data-testid="goal-proposals">
    {#each proposals as proposal (proposal.id)}
      <li>
        <Card variant="muted" size="sm" data-testid="goal-proposal">
          <div class="flex flex-wrap items-center gap-x-4 gap-y-3">
            <div class="min-w-48 flex-1 space-y-0.5">
              <p class="text-xs text-muted-foreground" data-testid="goal-proposal-status">
                {#if actions}
                  Waiting for your answer
                {:else}
                  Waiting for an owner of this site to answer
                {/if}
              </p>
              <p class="text-sm text-pretty">{proposalLine(proposal, viewerId)}</p>
            </div>
            {@render actions?.(proposal)}
          </div>
        </Card>
      </li>
    {/each}
  </ul>
{/if}
