<script lang="ts">
  import type { RoleSummaryWords } from "#lib/components/members/role-summary.svelte.js";
  import { cn } from "#lib/utils/index.js";

  interface Props {
    summary: RoleSummaryWords;
    id?: string;
    class?: string;
  }

  let { summary, id, class: className }: Props = $props();
</script>

<div {id} class={cn("mt-1 space-y-1 text-xs text-muted-foreground", className)}>
  <p>{summary.lead}</p>
  <ul class="list-disc space-y-0.5 pl-4">
    {#each summary.sees as item (item)}
      <li>{item}</li>
    {/each}
  </ul>
  <p>{summary.alerts}</p>
</div>
