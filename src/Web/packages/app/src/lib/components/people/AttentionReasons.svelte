<script lang="ts">
  import { resolve } from "$app/paths";
  import { getFlagRuleFacts } from "#lib/api/generated/flagRules.generated.remote.js";
  import { TenantOverviewAttentionKind, type TenantOverviewItem } from "@nocturne/api-client";
  import { Badge, type BadgeSize } from "#lib/components/ui/badge/index.js";
  import { alertLevelPrefix } from "#lib/components/status-pills/tracker-pill-style.svelte.js";
  import { alertLevel, SEVERITY_STYLES } from "#lib/utils/severity-style.js";
  import CircleDashed from "@lucide/svelte/icons/circle-dashed";
  import Flag from "@lucide/svelte/icons/flag";
  import History from "@lucide/svelte/icons/history";
  import Info from "@lucide/svelte/icons/info";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { attentionPhrase } from "./attention-phrases.svelte.js";
  import { flagFacts, flagReasons, isMarkedLevel, isStrongLevel } from "./flag-reasons.js";
  import { findFact } from "./flag-rule-form.js";
  import {
    ruleLevelLabel,
    ruleReasonDetails,
    ruleReasonLines,
    ruleReasonPhrase,
    ruleReasonShort,
  } from "./flag-rule-text.svelte.js";

  interface Props {
    person: TenantOverviewItem;
    size?: "sm" | "lg" | "xl" | "2xl";
    /** One line, cut with an ellipsis: the first live reason, else the flags. */
    compact?: boolean;
    /** Each flag as its full sentence with its details, where there is room for them. */
    detailed?: boolean;
    /**
     * In `detailed`, a team rule's team as a link to its page. Off where the reasons are already
     * inside a link.
     */
    linkTeams?: boolean;
    /**
     * In a roster row, only the live reasons: the row states the flags and the alerts as marks
     * beside the name.
     */
    row?: boolean;
  }

  const {
    person,
    size = "sm",
    compact = false,
    detailed = false,
    linkTeams = false,
    row = false,
  }: Props = $props();
  const textClass = $derived(
    { sm: "text-xs", lg: "text-base", xl: "text-xl", "2xl": "text-3xl" }[size]
  );
  const iconClass = $derived({ sm: "size-3.5", lg: "size-4", xl: "size-5", "2xl": "size-7" }[size]);
  const markSize = $derived<BadgeSize>(
    ({ sm: "sm", lg: "default", xl: "lg", "2xl": "lg" } as const)[size]
  );

  const live = $derived(
    (person.attention ?? [])
      .filter((reason) => reason.kind !== TenantOverviewAttentionKind.FlagRule)
      .filter((reason) => !(row && reason.kind === TenantOverviewAttentionKind.ActiveAlert))
      .map((reason) => ({ reason, phrase: attentionPhrase(reason, person) }))
      .filter((entry) => entry.phrase !== "")
      .slice(0, compact ? 1 : undefined)
  );
  const flags = $derived(flagReasons(person.attention));
  const facts = $derived(flagFacts(flags));
  const showFlags = $derived(!row && flags.length > 0 && !(compact && live.length > 0));
  const description = $derived(flags.map(({ rule, level }) => ruleReasonLines(rule, level)));
  /**
   * The fact catalogue names a glucose band by its edge; one read serves every row and the rules
   * strip.
   */
  const factsQuery = $derived(showFlags && !detailed ? getFlagRuleFacts() : null);
  const catalogue = $derived(factsQuery?.current?.facts ?? []);
</script>

{#if live.length > 0 || showFlags}
  <ul
    class="flex gap-x-3 gap-y-0.5 {compact ? 'min-w-0' : 'flex-wrap'}"
    data-testid="attention-reasons"
  >
    {#each live as { reason, phrase }, index (index)}
      {@const level = alertLevel(reason.level ?? null)}
      {@const prefix = alertLevelPrefix(level)}
      {@const noReading = reason.kind === TenantOverviewAttentionKind.NoRecentReading}
      <li
        class="flex min-w-0 items-center gap-1 {textClass} font-medium {noReading
          ? 'text-muted-foreground'
          : SEVERITY_STYLES[level].text}"
      >
        {#if noReading}
          <History class="shrink-0 {iconClass}" aria-hidden="true" />
        {:else if prefix}
          <TriangleAlert class="shrink-0 {iconClass}" aria-hidden="true" />
        {:else}
          <Info class="shrink-0 {iconClass}" aria-hidden="true" />
        {/if}
        {#if prefix}
          <span class="sr-only">{prefix}</span>
        {/if}
        <span class={compact ? "truncate" : ""}>{phrase}</span>
      </li>
    {/each}
    {#if showFlags && detailed}
      {#each flags as { rule, level }, index (index)}
        <li
          class="flex min-w-0 basis-full items-start gap-1 {textClass}"
          data-testid="attention-flag"
        >
          <Flag class="mt-0.5 shrink-0 text-muted-foreground {iconClass}" aria-hidden="true" />
          <span class="min-w-0">
            <span class={isStrongLevel(level) ? "font-medium" : ""}>{ruleReasonPhrase(rule)}</span>
            {#if isMarkedLevel(level)}
              <Badge variant="outline" size={markSize} class="ml-1 align-middle"
                >{ruleLevelLabel(level)}</Badge
              >
            {/if}
            {#each ruleReasonDetails(rule) as detail (detail)}
              <span class="block text-muted-foreground">{detail}</span>
            {/each}
            {#if rule.team?.id && linkTeams}
              <a
                class="block w-fit text-muted-foreground underline underline-offset-4"
                href={resolve("/(authenticated)/people/rules")}
                data-testid="attention-rule-team"
              >
                Team: {rule.team.name}
              </a>
            {:else if rule.team?.id}
              <span class="block text-muted-foreground" data-testid="attention-rule-team">
                Team: {rule.team.name}
              </span>
            {/if}
          </span>
        </li>
      {/each}
    {:else if showFlags}
      <li
        class="flex min-w-0 items-start gap-1 {textClass} {compact ? '' : 'basis-full'}"
        title={description.map((lines) => lines.join("\n")).join("\n\n")}
        data-testid="attention-flags"
      >
        <Flag class="mt-[0.2em] shrink-0 text-muted-foreground {iconClass}" aria-hidden="true" />
        <span class="sr-only">
          {#each description as lines, index (index)}
            <span>{lines.join(". ")}.</span>
          {/each}
        </span>
        <span aria-hidden="true" class="min-w-0 {compact ? 'truncate' : 'line-clamp-2'}">
          {#each facts as fact, index (fact.key)}
            {#if index > 0}
              <span class="mx-1 text-muted-foreground">·</span><wbr />
            {/if}
            <span class="whitespace-nowrap {isStrongLevel(fact.level) ? 'font-medium' : ''}"
              >{ruleReasonShort(
                fact.rule,
                findFact(catalogue, fact.rule.dataset, fact.rule.field)
              )}{#if fact.rule.coverage != null}<CircleDashed
                  class="ml-1 inline-block align-text-bottom text-muted-foreground {iconClass}"
                  data-testid="attention-flag-limited"
                />{/if}{#if isMarkedLevel(fact.level)}<Badge
                  variant="outline"
                  size={markSize}
                  class="ml-1 align-middle">{ruleLevelLabel(fact.level)}</Badge
                >{/if}{#if fact.yours}<Badge
                  variant="outline"
                  size={markSize}
                  class="ml-1 align-middle">Yours</Badge
                >{/if}</span
            >
          {/each}
        </span>
      </li>
    {/if}
  </ul>
{/if}
