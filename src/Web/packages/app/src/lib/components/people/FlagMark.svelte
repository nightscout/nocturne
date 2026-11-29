<!--
  Marks a figure a period flag is about: an outline, a heavier weight and a flag icon, with the flag's value, threshold
  and period stated for a screen reader. With no flag it shows the figure as it is.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import type { TenantOverviewRuleReason } from "@nocturne/api-client";
  import Flag from "@lucide/svelte/icons/flag";
  import { ruleReasonPhrase } from "./flag-rule-text.svelte.js";

  interface Props {
    /** The flags about the figure; none leaves it unmarked. */
    flags?: TenantOverviewRuleReason[];
    class?: string;
    children: Snippet;
  }

  const { flags = [], class: className = "", children }: Props = $props();
</script>

{#if flags.length > 0}
  <span
    class="inline-flex items-center gap-1 rounded-sm px-1 font-semibold ring-1 ring-border ring-inset {className}"
    data-testid="flag-mark"
  >
    <Flag class="size-3 shrink-0 text-muted-foreground" aria-hidden="true" />
    {@render children()}
    {#each flags as flag (flag.ruleId)}
      <span class="sr-only">Flagged: {ruleReasonPhrase(flag)}.</span>
    {/each}
  </span>
{:else}
  {@render children()}
{/if}
