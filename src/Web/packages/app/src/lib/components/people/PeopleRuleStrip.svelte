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
  const failed = $derived(!!personal.error || !!factsQuery.error);
  const ready = $derived(
    !!personal.current && !!factsQuery.current && ofTeams.every(({ query }) => query.current || query.error)
  );

  interface Chip {
    key: string;
    text: string;
    sentence: string;
    cannotCheckCount: number;
  }

  interface Group {
    key: string;
    team: TenantOverviewRuleTeam | null;
    /** A team whose rules did not load; the other groups still show. */
    failed: boolean;
    chips: Chip[];
  }

  function ruleKey(summary: FlagRuleSummary): string {
    const rule = summary.rule;
    return `${rule.dataset}.${rule.field}.${rule.days ?? "now"}.${rule.comparison}.${rule.value}`;
  }

  /**
   * Each team's rules under its name, then the viewer's own under Yours. A personal rule a team holds the same shows
   * only as the team's, as the flags under a name do.
   */
  const groups = $derived.by((): Group[] => {
    const facts = factsQuery.current?.facts ?? [];
    const chipOf = (summary: FlagRuleSummary): Chip => {
      const rule = summary.rule;
      const fact = findFact(facts, rule.dataset, rule.field);
      const label = fact?.field.label ?? rule.field ?? "";
      return {
        key: ruleKey(summary),
        text: ruleChipText(rule, label, fact?.field.unit),
        sentence: ruleSentence(rule, label, fact?.field.unit),
        cannotCheckCount: summary.cannotCheckCount ?? 0,
      };
    };
    const ofTeam = ofTeams.map(({ team, query }) => ({
      key: team.id!,
      team,
      failed: !query.current,
      chips: (query.current?.rules ?? []).map(chipOf),
    }));
    const held = ofTeam.flatMap((group) => group.chips.map((chip) => chip.key));
    const yours = (personal.current?.rules ?? []).map(chipOf).filter((chip) => !held.includes(chip.key));
    return [...ofTeam, { key: "yours", team: null, failed: false, chips: yours }].filter(
      (group) => group.failed || group.chips.length > 0
    );
  });
  const count = $derived(groups.reduce((sum, group) => sum + group.chips.length, 0));

  let open = $state(false);

  function cannotCheckText(chip: Chip, team: TenantOverviewRuleTeam | null): string | null {
    if (chip.cannotCheckCount <= 0) return null;
    return team
      ? `Cannot be checked for ${chip.cannotCheckCount} of the people this team follows that you can see`
      : `Cannot be checked for ${chip.cannotCheckCount} of the people you follow`;
  }

  function titleOf(chip: Chip, team: TenantOverviewRuleTeam | null): string {
    const lines = [chip.sentence, team ? `Team: ${team.name}` : "Your rule"];
    const cannotCheck = cannotCheckText(chip, team);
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
    {#if groups.length === 0}
      <p class="text-sm text-muted-foreground" data-testid="people-rule-strip-empty">
        No flag rules.
      </p>
    {:else}
      <Button
        variant="subtle"
        size="sm"
        class="@2xl:hidden"
        aria-expanded={open}
        aria-controls="{id}-chips"
        onclick={() => (open = !open)}
      >
        {plural(count, ["# flag rule", "# flag rules"])}
        <ChevronDown class="size-4 transition-transform {open ? 'rotate-180' : ''}" aria-hidden="true" />
      </Button>
      <div
        id="{id}-chips"
        class="{open ? 'flex' : 'hidden'} basis-full flex-wrap items-center gap-x-4 gap-y-1.5 @2xl:flex @2xl:basis-auto"
        data-testid="people-rule-chips"
      >
        {#each groups as group, index (group.key)}
          {#if group.failed}
            <p class="text-xs text-muted-foreground" data-testid="people-rule-group-failed">
              The rules of {group.team?.name} did not load.
            </p>
          {:else}
            <div class="flex flex-wrap items-center gap-1.5" data-testid="people-rule-group">
              <span id="{id}-group-{index}" class="text-xs text-muted-foreground">
                {group.team ? group.team.name : "Yours"}
              </span>
              <ul class="flex flex-wrap gap-1.5" aria-labelledby="{id}-group-{index}">
                {#each group.chips as chip (chip.key)}
                  {@const cannotCheck = cannotCheckText(chip, group.team)}
                  <li>
                    <Badge variant="outline" title={titleOf(chip, group.team)} data-testid="people-rule-chip">
                      {chip.text}
                      {#if cannotCheck}
                        <span class="text-muted-foreground" aria-hidden="true">
                          · {chip.cannotCheckCount} not checked
                        </span>
                        <span class="sr-only">. {cannotCheck}</span>
                      {/if}
                    </Badge>
                  </li>
                {/each}
              </ul>
            </div>
          {/if}
        {/each}
      </div>
    {/if}
    <Button
      variant="ghost-muted"
      size="sm"
      class="ml-auto"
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
