<script lang="ts">
  import { previewFlagRule } from "#lib/api/generated/flagRules.generated.remote.js";
  import type { FlagRulePreview, FlagRuleRequest } from "@nocturne/api-client";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import {
    cannotCheckSentence,
    previewPendingSentence,
    previewSentence,
  } from "./flag-rule-text.svelte.js";

  interface Props {
    /** The draft as the API takes it; null while the form does not hold a rule that can be saved. */
    request: FlagRuleRequest | null;
    /** The team whose rule it would be; null for the viewer's own. */
    teamId: string | null;
  }

  const { request, teamId }: Props = $props();

  /** How long the draft must stay unchanged before it is counted. */
  const SETTLE_MS = 400;
  /** How long to wait before counting again while some figures are still loading. */
  const PENDING_RETRY_MS = 3000;

  type PreviewArgs = Parameters<typeof previewFlagRule>[0];

  let settled = $state<PreviewArgs | null>(null);
  let last = $state<FlagRulePreview | null>(null);

  $effect(() => {
    const next: PreviewArgs | null = request?.comparison && request.value != null
      ? {
          dataset: request.dataset,
          field: request.field,
          days: request.days ?? undefined,
          comparison: request.comparison,
          value: request.value,
          teamId: teamId ?? undefined,
        }
      : null;
    const timer = setTimeout(() => (settled = next), SETTLE_MS);
    return () => clearTimeout(timer);
  });

  const query = $derived(settled ? previewFlagRule(settled) : null);
  const preview = $derived(query?.current ?? last);
  const loading = $derived(!!query && !query.current && !query.error);

  $effect(() => {
    if (query?.current) last = query.current;
  });

  $effect(() => {
    const pending = query?.current?.pending ?? 0;
    if (!query || pending === 0) return;
    const timer = setTimeout(() => void query.refresh(), PENDING_RETRY_MS);
    return () => clearTimeout(timer);
  });
</script>

{#if settled}
  <div
    class="space-y-0.5 text-sm"
    aria-live="polite"
    aria-busy={loading}
    data-testid="flag-rule-preview"
  >
    {#if query?.error}
      <p class="text-muted-foreground">Could not count the people this rule flags.</p>
    {:else if preview}
      {@const sentence = previewSentence(preview)}
      <p class="flex items-center gap-1.5 font-medium tabular-nums">
        {#if loading}
          <Loader2 class="size-3.5 animate-spin text-muted-foreground" aria-hidden="true" />
        {/if}
        {#if sentence}
          {sentence}
        {:else if preview.pending === 0}
          This rule cannot be checked for any of these people.
        {/if}
      </p>
      {#if preview.pending > 0}
        <p class="text-xs text-muted-foreground">{previewPendingSentence(preview.pending)}</p>
      {/if}
      {#if preview.cannotCheck > 0}
        <p class="text-xs text-muted-foreground">{cannotCheckSentence(preview.cannotCheck, teamId !== null)}</p>
      {/if}
    {:else}
      <p class="flex items-center gap-1.5 text-muted-foreground">
        <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
        Counting the people this rule flags…
      </p>
    {/if}
  </div>
{/if}
