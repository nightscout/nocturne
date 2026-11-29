<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import {
    getFlagRuleFacts,
    getFlagRules,
    getTeamFlagRules,
  } from "#lib/api/generated/flagRules.generated.remote.js";
  import type { FlagRuleSummary, TenantOverviewRuleTeam } from "@nocturne/api-client";
  import { demoSubjectAccess } from "#lib/authorization/demo-subject.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { plural } from "#lib/utils/plural.js";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import Settings2 from "@lucide/svelte/icons/settings-2";
  import { findFact } from "./flag-rule-form.js";
  import { ruleChipText, ruleSentence } from "./flag-rule-text.svelte.js";

  interface Props {
    /** The teams whose rules the list was judged by, as the overview names them. */
    teams: TenantOverviewRuleTeam[];
  }

  const { teams }: Props = $props();

  const id = $props.id();
  const canEdit = $derived(demoSubjectAccess(page.data).canWriteStaffRecords);
  const personal = getFlagRules();
  const factsQuery = getFlagRuleFacts();
  const ofTeams = $derived(
    teams.filter((team) => team.id).map((team) => ({ team, query: getTeamFlagRules(team.id!) }))
  );
  const queries = $derived([personal, factsQuery, ...ofTeams.map(({ query }) => query)]);
  const failed = $derived(queries.some((query) => query.error));
  const ready = $derived(queries.every((query) => query.current));

  interface Chip {
    key: string;
    text: string;
    sentence: string;
    team: TenantOverviewRuleTeam | null;
    cannotCheckCount: number;
  }

  /** Each rule once: a personal rule a team holds the same shows as the team's, as the flags under a name do. */
  const chips = $derived.by(() => {
    const facts = factsQuery.current?.facts ?? [];
    const shown = new Map<string, Chip>();
    const add = (summary: FlagRuleSummary, team: TenantOverviewRuleTeam | null) => {
      const rule = summary.rule;
      const key = `${rule.dataset}.${rule.field}.${rule.days ?? "now"}.${rule.comparison}.${rule.value}`;
      if (shown.has(key)) return;
      const fact = findFact(facts, rule.dataset, rule.field);
      const label = fact?.field.label ?? rule.field ?? "";
      shown.set(key, {
        key,
        text: ruleChipText(rule, label, fact?.field.unit),
        sentence: ruleSentence(rule, label, fact?.field.unit),
        team,
        cannotCheckCount: summary.cannotCheckCount ?? 0,
      });
    };
    for (const { team, query } of ofTeams) for (const summary of query.current?.rules ?? []) add(summary, team);
    for (const summary of personal.current?.rules ?? []) add(summary, null);
    return [...shown.values()];
  });

  let open = $state(false);

  function cannotCheckText(chip: Chip): string | null {
    if (chip.cannotCheckCount <= 0) return null;
    return chip.team
      ? `Cannot be checked for ${chip.cannotCheckCount} of the people this team follows that you can see`
      : `Cannot be checked for ${chip.cannotCheckCount} of the people you follow`;
  }

  function titleOf(chip: Chip): string {
    const lines = [chip.sentence, chip.team ? `Team: ${chip.team.name}` : "Your rule"];
    const cannotCheck = cannotCheckText(chip);
    if (cannotCheck) lines.push(cannotCheck);
    return lines.join("\n");
  }
</script>

{#if failed}
  <p class="flex min-h-8 flex-wrap items-center gap-x-1 text-sm text-muted-foreground" data-testid="people-rule-strip">
    The flag rules did not load.
    <a class="underline underline-offset-4" href={resolve("/(authenticated)/people/rules")}>See your rules</a>
  </p>
{:else if ready}
  <section
    class="flex min-h-8 flex-wrap items-center gap-x-2 gap-y-1.5"
    aria-labelledby="{id}-heading"
    data-testid="people-rule-strip"
  >
    <h2 id="{id}-heading" class="sr-only text-sm text-muted-foreground @2xl:not-sr-only">
      Flag rules
    </h2>
    {#if chips.length === 0}
      <p class="text-sm text-muted-foreground" data-testid="people-rule-strip-empty">
        No flag rules.
      </p>
    {:else}
      <Button
        variant="ghost"
        size="sm"
        class="@2xl:hidden"
        aria-expanded={open}
        aria-controls="{id}-chips"
        onclick={() => (open = !open)}
      >
        {plural(chips.length, ["# flag rule", "# flag rules"])}
        <ChevronDown class="size-4 transition-transform {open ? 'rotate-180' : ''}" aria-hidden="true" />
      </Button>
      <ul
        id="{id}-chips"
        class="{open ? 'flex' : 'hidden'} basis-full flex-wrap gap-1.5 @2xl:flex @2xl:basis-auto"
        data-testid="people-rule-chips"
      >
        {#each chips as chip (chip.key)}
          {@const cannotCheck = cannotCheckText(chip)}
          <li>
            <Badge variant="outline" class="font-normal" title={titleOf(chip)} data-testid="people-rule-chip">
              {chip.text}
              {#if !chip.team}
                <span class="text-muted-foreground">· Yours</span>
              {/if}
              {#if cannotCheck}
                <span class="sr-only">. {cannotCheck}</span>
              {/if}
            </Badge>
          </li>
        {/each}
      </ul>
    {/if}
    <Button
      variant="ghost"
      size="sm"
      class="ml-auto text-muted-foreground"
      href={resolve("/(authenticated)/people/rules")}
    >
      <Settings2 class="size-4" aria-hidden="true" />
      {canEdit ? "Edit your rules" : "See your rules"}
    </Button>
  </section>
{:else}
  <!-- Holds the strip's line while the rules load, so the list below it does not move when they arrive. -->
  <div class="h-8" aria-hidden="true"></div>
{/if}
