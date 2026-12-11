<script lang="ts">
  import { previewFlagRule } from "#lib/api/generated/flagRules.generated.remote.js";
  import type { FlagRulePreview, FlagRuleRequest } from "@nocturne/api-client";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { RULES_PENDING_REREAD_MS } from "./rules-pending.js";
  import {
    cannotCheckSentence,
    previewIncompleteSentence,
    previewNoPeopleSentence,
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
  /** How many times one draft is counted again while some figures are still loading. */
  const MAX_PENDING_REREADS = 6;

  type PreviewArgs = Parameters<typeof previewFlagRule>[0];

  let settled = $state<PreviewArgs | null>(null);
  let last = $state<FlagRulePreview | null>(null);
  let visible = $state(typeof document === "undefined" || !document.hidden);
  /** The re-reads of the settled draft; a count kept for another draft does not apply. */
  let rereads = $state<{ of: PreviewArgs | null; count: number }>({ of: null, count: 0 });

  $effect(() => {
    const next: PreviewArgs | null =
      request?.comparison && request.value != null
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
  const rereadCount = $derived(rereads.of === settled ? rereads.count : 0);
  const incomplete = $derived(
    !!preview && preview.pending > 0 && rereadCount >= MAX_PENDING_REREADS
  );

  $effect(() => {
    if (query?.current) last = query.current;
  });

  $effect(() => {
    const pending = query?.current?.pending ?? 0;
    if (!query || pending === 0 || !visible || rereadCount >= MAX_PENDING_REREADS) return;
    const counted = settled;
    const next = rereadCount + 1;
    const target = query;
    const timer = setTimeout(() => {
      rereads = { of: counted, count: next };
      void target.refresh();
    }, RULES_PENDING_REREAD_MS);
    return () => clearTimeout(timer);
  });

  /** The one line the live region announces: the count, or why there is none. */
  const announced = $derived.by(() => {
    if (!settled) return "";
    if (query?.error) return "Could not count the people this rule flags.";
    if (!preview) return "Counting the people this rule flags…";
    const sentence = previewSentence(preview);
    if (sentence) return sentence;
    if (preview.pending > 0) return "";
    if (preview.cannotCheck > 0) return "This rule cannot be checked for any of these people.";
    return previewNoPeopleSentence(teamId !== null);
  });
</script>

<svelte:document onvisibilitychange={() => (visible = !document.hidden)} />

<div class="space-y-0.5 text-sm" data-testid="flag-rule-preview">
  <div class="flex items-center gap-1.5">
    {#if settled && loading}
      <Loader2 class="size-3.5 shrink-0 animate-spin text-muted-foreground" aria-hidden="true" />
    {/if}
    <p
      class={["tabular-nums", query?.error || !preview ? "text-muted-foreground" : "font-medium"]}
      aria-live="polite"
      aria-atomic="true"
      aria-busy={loading}
      data-testid="flag-rule-preview-count"
    >
      {announced}
    </p>
  </div>
  {#if settled && preview && !query?.error}
    {#if incomplete}
      <p class="text-xs text-muted-foreground">{previewIncompleteSentence(preview.pending)}</p>
    {:else if preview.pending > 0}
      <p class="text-xs text-muted-foreground">{previewPendingSentence(preview.pending)}</p>
    {/if}
    {#if preview.cannotCheck > 0}
      <p class="text-xs text-muted-foreground">
        {cannotCheckSentence(preview.cannotCheck, teamId !== null)}
      </p>
    {/if}
  {/if}
</div>
