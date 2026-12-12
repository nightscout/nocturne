<!--
  The one place a roster row shows the period flags a person met: a neutral flag, with the count first when there is
  more than one, and each flag's figure and rule behind it (RowDisclosure). A flag is a fact, never an alarm, so the
  mark takes no severity colour; a level of hazard or above is stated in words in the list.
-->
<script lang="ts">
  import { getFlagRuleFacts } from "#lib/api/generated/flagRules.generated.remote.js";
  import type { TenantOverviewItem } from "@nocturne/api-client";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { formatNumber } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import CircleDashed from "@lucide/svelte/icons/circle-dashed";
  import Flag from "@lucide/svelte/icons/flag";
  import RowDisclosure from "./RowDisclosure.svelte";
  import { flagFacts, flagReasons, isMarkedLevel, isStrongLevel } from "./flag-reasons.js";
  import { findFact } from "./flag-rule-form.js";
  import { ruleLevelLabel, ruleReasonDetails, ruleReasonLine } from "./flag-rule-text.svelte.js";

  interface Props {
    person: TenantOverviewItem;
  }

  const { person }: Props = $props();

  const facts = $derived(flagFacts(flagReasons(person.attention)));
  /** As in AttentionReasons: one read of the fact catalogue serves every row. */
  const factsQuery = $derived(facts.length > 0 ? getFlagRuleFacts() : null);
  const catalogue = $derived(factsQuery?.current?.facts ?? []);
  const lines = $derived(
    facts.map((fact) => ({
      ...fact,
      text: ruleReasonLine(fact.rule, findFact(catalogue, fact.rule.dataset, fact.rule.field)),
      details: ruleReasonDetails(fact.rule),
      limited: fact.rule.coverage != null,
      levelWord: isMarkedLevel(fact.level) ? ruleLevelLabel(fact.level) : null,
    }))
  );
  const description = $derived(
    lines
      .map((line) =>
        [line.text, ...line.details, ...(line.levelWord ? [`Level: ${line.levelWord}`] : [])].join(
          ". "
        )
      )
      .join(". ")
  );
</script>

{#if lines.length > 0}
  <RowDisclosure
    label={plural(lines.length, ["# flag", "# flags"])}
    description="{description}."
    testid="flag-trigger"
  >
    {#snippet trigger()}
      {#if lines.length > 1}
        <span class="tabular-nums" aria-hidden="true" data-testid="flag-count"
          >{formatNumber(lines.length)}</span
        >
      {/if}
      <Flag class="size-3.5" aria-hidden="true" />
    {/snippet}
    {#snippet detail()}
      <ul class="space-y-1.5" data-testid="flag-list">
        {#each lines as line (line.key)}
          <li>
            <span class={isStrongLevel(line.level) ? "font-medium" : ""}>{line.text}</span>
            {#if line.levelWord}
              <Badge variant="outline" size="sm" class="ml-1 align-middle">{line.levelWord}</Badge>
            {/if}
            {#each line.details as detail (detail)}
              <span class="flex items-center gap-1 text-muted-foreground">
                {#if line.limited && detail === line.details.at(-1)}
                  <CircleDashed
                    class="size-3.5 shrink-0"
                    aria-hidden="true"
                    data-testid="flag-limited"
                  />
                {/if}
                {detail}
              </span>
            {/each}
          </li>
        {/each}
      </ul>
    {/snippet}
  </RowDisclosure>
{/if}
