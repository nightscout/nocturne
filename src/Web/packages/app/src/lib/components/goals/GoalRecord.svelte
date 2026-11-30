<!--
  Who set, proposed, agreed to and reached a goal and the steps before it, newest first. Each goal's entries are the
  API's, in the API's order.
-->
<script lang="ts">
  import type { GoalView } from "@nocturne/api-client";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import { recordLine } from "./goal-phrases.svelte.js";

  interface Props {
    /** The goal, then each goal it follows, the newest first. */
    goals: GoalView[];
    /** The reader's own subject, written as "You". */
    viewerId?: string;
  }

  const { goals, viewerId }: Props = $props();

  const entries = $derived(goals.flatMap((goal) => goal.record.map((entry) => ({ goal, entry }))));
</script>

<ol class="divide-y divide-border" data-testid="goal-record">
  {#each entries as { goal, entry } (goal.id + entry.at + entry.kind)}
    <li class="py-2.5 first:pt-0 last:pb-0">
      <time datetime={entry.at} class="block text-xs text-muted-foreground">
        {formatMediumDate(entry.at)}
      </time>
      <span class="text-sm">{recordLine(goal, entry, viewerId)}</span>
    </li>
  {/each}
</ol>
