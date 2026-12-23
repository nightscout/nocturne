<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import {
    getFlagRuleFacts,
    getFlagRules,
    getTeamFlagRules,
  } from "#lib/api/generated/flagRules.generated.remote.js";
  import type { FlagRuleSummary, PeopleFilter, TenantOverviewRuleTeam } from "@nocturne/api-client";
  import { demoSubjectAccess } from "#lib/authorization/demo-subject.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Toggle } from "#lib/components/ui/toggle/index.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import { formatList } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import Check from "@lucide/svelte/icons/check";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import Flag from "@lucide/svelte/icons/flag";
  import Settings2 from "@lucide/svelte/icons/settings-2";
  import { findFact } from "./flag-rule-form.js";
  import {
    cannotCheckSentence,
    measureOf,
    ruleChipText,
    ruleSentence,
  } from "./flag-rule-text.svelte.js";
  import {
    MAX_FILTERS,
    encodeFilters,
    factFilterOf,
    hasFilter,
    toggleFilter,
  } from "./people-query.js";

  interface Props {
    /** The teams whose rules the list was judged by, as the overview names them. */
    teams: TenantOverviewRuleTeam[];
    /** The filters the list is read with. */
    filters: PeopleFilter[];
    onFilter: (filters: PeopleFilter[]) => void;
  }

  const { teams, filters, onFilter }: Props = $props();

  const id = $props.id();
  const canEdit = $derived(demoSubjectAccess(page.data).canWriteStaffRecords);
  const personal = getFlagRules();
  const factsQuery = getFlagRuleFacts();
  const ofTeams = $derived(
    teams.filter((team) => team.id).map((team) => ({ team, query: getTeamFlagRules(team.id!) }))
  );
  const failed = $derived(!!personal.error || !!factsQuery.error);
  const ready = $derived(
    !!personal.current &&
      !!factsQuery.current &&
      ofTeams.every(({ query }) => query.current || query.error)
  );

  /** Who holds a rule: a team, or the viewer where `team` is null. */
  interface Owner {
    team: TenantOverviewRuleTeam | null;
    cannotCheckCount: number;
  }

  interface Chip {
    key: string;
    text: string;
    sentence: string;
    /** The data filter with the rule's own condition. */
    filter: PeopleFilter;
    owners: Owner[];
  }

  /**
   * One chip for each condition: a rule two teams hold the same is one chip that names both. A
   * personal rule a team holds the same shows only as the team's, as the flags under a name do.
   */
  const chips = $derived.by((): Chip[] => {
    const facts = factsQuery.current?.facts ?? [];
    // eslint-disable-next-line svelte/prefer-svelte-reactivity -- a value built and returned, never state
    const byKey = new Map<string, Chip>();
    const add = (summary: FlagRuleSummary, team: TenantOverviewRuleTeam | null) => {
      const rule = summary.rule;
      const filter = factFilterOf(rule);
      const key = encodeFilters([filter]);
      const owner = { team, cannotCheckCount: summary.cannotCheckCount ?? 0 };
      const held = byKey.get(key);
      if (held) {
        if (team) held.owners.push(owner);
        return;
      }
      const fact = findFact(facts, rule.dataset, rule.field);
      const label = fact?.field.label ?? rule.field ?? "";
      byKey.set(key, {
        key,
        text: ruleChipText(rule, fact, label),
        sentence: ruleSentence(rule, label, measureOf(fact)),
        filter,
        owners: [owner],
      });
    };
    for (const { team, query } of ofTeams) {
      for (const summary of query.current?.rules ?? []) add(summary, team);
    }
    for (const summary of personal.current?.rules ?? []) add(summary, null);
    return [...byKey.values()];
  });
  /** The teams whose rules did not load; the other rules still show. */
  const failedTeams = $derived(
    ofTeams.filter(({ query }) => !query.current).map(({ team }) => team)
  );
  const atLimit = $derived(filters.length >= MAX_FILTERS);

  let open = $state(false);

  function isYours(chip: Chip): boolean {
    return chip.owners.every((owner) => owner.team === null);
  }

  function ownerLine(chip: Chip): string {
    if (isYours(chip)) return "Your rule";
    const names = chip.owners.map((owner) => owner.team?.name ?? "");
    return `${plural(names.length, ["Team", "Teams"])}: ${formatList(names)}`;
  }

  function cannotCheckLines(chip: Chip): string[] {
    return chip.owners
      .filter((owner) => owner.cannotCheckCount > 0)
      .map((owner) => {
        const sentence = cannotCheckSentence(owner.cannotCheckCount, owner.team !== null);
        return chip.owners.length > 1 ? `${owner.team?.name}: ${sentence}` : sentence;
      });
  }

  function toggle(chip: Chip, blocked: boolean) {
    if (!blocked) onFilter(toggleFilter(filters, chip.filter));
  }
</script>

{#snippet details(chip: Chip, blocked: boolean)}
  <span class="block">{chip.sentence}</span>
  <span class="block">{ownerLine(chip)}</span>
  {#if !isYours(chip)}
    <span class="block">Shows all the people in this list that match this condition.</span>
  {/if}
  {#each cannotCheckLines(chip) as line, at (at)}
    <span class="block">{line}</span>
  {/each}
  {#if blocked}
    <span class="block">
      You have {MAX_FILTERS} filters, the maximum. Remove a filter to add this filter.
    </span>
  {/if}
{/snippet}

{#if failed}
  <p
    class="flex min-h-8 flex-wrap items-center gap-x-1 text-sm text-muted-foreground"
    data-testid="people-rule-strip"
  >
    The flag rules did not load.
    <a class="underline underline-offset-4" href={resolve("/(authenticated)/people/rules")}>
      See flag rules
    </a>
  </p>
{:else if ready}
  <Tooltip.Provider delayDuration={300}>
    <section
      class="flex min-h-8 flex-wrap items-center gap-x-2 gap-y-1.5"
      aria-label="Flag rules"
      data-testid="people-rule-strip"
    >
      {#if chips.length === 0 && failedTeams.length === 0}
        <p class="text-sm text-muted-foreground" data-testid="people-rule-strip-empty">
          No flag rules.
        </p>
      {:else}
        {#if chips.length > 0}
          <Button
            variant="subtle"
            size="sm"
            class="@2xl:hidden"
            aria-expanded={open}
            aria-controls="{id}-chips"
            onclick={() => (open = !open)}
          >
            {plural(chips.length, ["# flag rule", "# flag rules"])}
            <ChevronDown
              class="size-4 transition-transform {open ? 'rotate-180' : ''}"
              aria-hidden="true"
            />
          </Button>
        {/if}
        <div
          id="{id}-chips"
          class="{open || chips.length === 0
            ? 'flex'
            : 'hidden'} order-last basis-full flex-wrap items-center gap-x-4 gap-y-1.5 @2xl:order-none @2xl:flex @2xl:basis-auto"
          data-testid="people-rule-chips"
        >
          {#if chips.length > 0}
            <ul
              class="flex flex-wrap items-center gap-1.5"
              aria-label="Filter the list by the condition of a flag rule"
            >
              <li class="hidden @2xl:block" aria-hidden="true">
                <Flag class="size-4 text-muted-foreground" />
              </li>
              {#each chips as chip, index (chip.key)}
                {@const pressed = hasFilter(filters, chip.filter)}
                {@const blocked = atLimit && !pressed}
                <li>
                  <Tooltip.Root>
                    <Tooltip.Trigger>
                      {#snippet child({ props })}
                        <Toggle
                          {...props}
                          type="button"
                          variant="outline"
                          size="xs"
                          bind:pressed={() => pressed, () => {}}
                          onPressedChange={() => toggle(chip, blocked)}
                          aria-disabled={blocked ? "true" : undefined}
                          aria-describedby="{id}-rule-{index}"
                          data-testid="people-rule-chip"
                        >
                          {#if pressed}
                            <Check class="size-3" aria-hidden="true" />
                          {/if}
                          {chip.text}
                          {#if isYours(chip)}
                            <span
                              class="font-normal text-muted-foreground"
                              data-testid="people-rule-yours"
                            >
                              Yours
                            </span>
                          {/if}
                        </Toggle>
                      {/snippet}
                    </Tooltip.Trigger>
                    <Tooltip.Content class="max-w-72 text-left" data-testid="people-rule-tooltip">
                      <span class="flex flex-col gap-1">{@render details(chip, blocked)}</span>
                    </Tooltip.Content>
                  </Tooltip.Root>
                  <span id="{id}-rule-{index}" class="sr-only">
                    {@render details(chip, blocked)}
                  </span>
                </li>
              {/each}
            </ul>
          {/if}
          {#each failedTeams as team (team.id)}
            <p class="text-xs text-muted-foreground" data-testid="people-rule-group-failed">
              The rules of {team.name} did not load.
            </p>
          {/each}
        </div>
      {/if}
      <Tooltip.Root>
        <Tooltip.Trigger>
          {#snippet child({ props })}
            <Button
              {...props}
              variant="ghost-muted"
              size="icon-sm"
              class="ml-auto"
              href={resolve("/(authenticated)/people/rules")}
              aria-label={canEdit ? "Edit flag rules" : "See flag rules"}
            >
              <Settings2 class="size-4" aria-hidden="true" />
            </Button>
          {/snippet}
        </Tooltip.Trigger>
        <Tooltip.Content>{canEdit ? "Edit flag rules" : "See flag rules"}</Tooltip.Content>
      </Tooltip.Root>
    </section>
  </Tooltip.Provider>
{:else}
  <!-- Holds the strip's line while the rules load, so the list below it does not move when they arrive. -->
  <div class="h-8" aria-hidden="true"></div>
{/if}
