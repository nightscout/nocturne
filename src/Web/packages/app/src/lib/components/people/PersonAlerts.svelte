<!--
  A person's active alerts in a roster row: a warning icon in the colour of the most severe level, with the count
  first when there is more than one, and each alert's name behind it (RowDisclosure). The button's name states the
  alerts, so the colour is never the only sign. The person's panel states them in full.
-->
<script lang="ts">
  import { TenantOverviewAttentionKind, type TenantOverviewItem } from "@nocturne/api-client";
  import {
    VALUE_TONE,
    alertLevel,
  } from "#lib/components/status-pills/tracker-pill-style.svelte.js";
  import { formatNumber } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import Lock from "@lucide/svelte/icons/lock";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import RowDisclosure from "./RowDisclosure.svelte";
  import { activeAlertPhrase } from "./attention-phrases.svelte.js";
  import { ruleLevelLabel } from "./flag-rule-text.svelte.js";

  interface Props {
    person: TenantOverviewItem;
  }

  const { person }: Props = $props();

  const count = $derived(person.activeAlertCount);
  const reason = $derived(
    person.attention?.find((reason) => reason.kind === TenantOverviewAttentionKind.ActiveAlert)
  );
  const names = $derived(reason?.alertNames ?? []);
  const heading = $derived(plural(count ?? 0, ["# active alert", "# active alerts"]));
  const levelLine = $derived.by(() => {
    if (!reason?.level) return null;
    const word = ruleLevelLabel(reason.level);
    return (count ?? 0) > 1 ? `Highest level: ${word}` : `Level: ${word}`;
  });
  const tone = $derived(VALUE_TONE[alertLevel(reason?.level ?? null)]);
</script>

{#if count == null}
  <span
    role="img"
    title="You do not have access to this person's alerts"
    aria-label="You do not have access to this person's alerts"
    class="relative inline-flex text-muted-foreground"
  >
    <Lock class="size-4" aria-hidden="true" />
  </span>
{:else if count > 0}
  <RowDisclosure
    label={reason ? activeAlertPhrase(reason, person) : heading}
    description={levelLine ? `${heading}. ${levelLine}.` : `${heading}.`}
    testid="alert-badge"
  >
    {#snippet trigger()}
      {#if count > 1}
        <span class="tabular-nums {tone}" aria-hidden="true" data-testid="alert-count"
          >{formatNumber(count)}</span
        >
      {/if}
      <TriangleAlert class="size-4 {tone}" aria-hidden="true" data-testid="alert-mark" />
    {/snippet}
    {#snippet detail()}
      <div class="space-y-1" data-testid="alert-list">
        <p class="font-medium">{heading}</p>
        {#if names.length > 0}
          <ul>
            {#each names as name (name)}
              <li>{name}</li>
            {/each}
          </ul>
        {/if}
        {#if levelLine}
          <p class="text-muted-foreground">{levelLine}</p>
        {/if}
      </div>
    {/snippet}
  </RowDisclosure>
{/if}
