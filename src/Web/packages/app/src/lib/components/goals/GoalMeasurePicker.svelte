<!--
  The first step of the goal editor: find the measure. The search field finds a measure or a consensus preset by its
  name, its section and group, or its unit, and Enter takes the first one found. With no search, the presets for the
  person's target group come first, then every measure in the sections and groups of the report builder's signal
  catalogue (each section closed, with its count), then the presets for other target groups. Sections, groups and
  which presets are for the person's group are the API's.
-->
<script lang="ts">
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Search from "@lucide/svelte/icons/search";
  import type { CustomReportFlagFact, GoalFact, GoalFactsResponse } from "@nocturne/api-client";
  import type { Snippet } from "svelte";
  import { Key } from "@nocturne/ui/keys";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import * as InputGroup from "#lib/components/ui/input-group/index.js";
  import * as Item from "#lib/components/ui/item/index.js";
  import {
    sectionLabel,
    sectionLabels,
    signalGroupLabel,
    signalGroupLabels,
  } from "#lib/components/reports/custom/workspace/vocabulary-words.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import {
    inForceLine,
    missingScopeLine,
    presetSetHeading,
    presetSource,
  } from "./goal-editor-phrases.svelte.js";
  import { missingScopeOf } from "./goal-editor.js";
  import {
    factKey,
    findMeasures,
    findPresets,
    measureSections,
    presetChoices,
    type PresetChoice,
  } from "./goal-measures.js";
  import { goalRule, goalWindow, unitLabel } from "./goal-phrases.svelte.js";

  interface Props {
    catalogue: GoalFactsResponse;
    /** An owner sets a goal; any other reader proposes one. */
    isOwner: boolean;
    /** The reader's scopes, for the measures their access does not include. */
    granted: readonly string[];
    onpreset: (choice: PresetChoice) => void;
    onfact: (fact: CustomReportFlagFact) => void;
  }

  const { catalogue, isOwner, granted, onpreset, onfact }: Props = $props();

  let query = $state("");
  let list = $state<HTMLElement | null>(null);

  /**
   * Why the reader cannot write a new goal on the fact, or null when they can. A fact with a goal
   * in force takes only that goal's next step.
   */
  function unavailable(listed: GoalFact): string | null {
    const scope = missingScopeOf(listed.fact, granted);
    if (scope !== null) return missingScopeLine(scope);
    return listed.goalInForceId ? inForceLine(isOwner) : null;
  }

  const first = $derived(presetChoices(catalogue.presets, catalogue.facts));
  const others = $derived(presetChoices(catalogue.otherGroupPresets, catalogue.facts));
  const sections = $derived(
    measureSections(
      catalogue.facts,
      Object.keys(sectionLabels()),
      Object.keys(signalGroupLabels())
    )
  );

  function unitOf(fact: CustomReportFlagFact): string {
    return unitLabel({ unit: fact.field.unit, glucose: fact.glucose });
  }

  function factWords(listed: GoalFact) {
    return {
      name: listed.fact.field.label,
      other: [
        sectionLabel(listed.section),
        signalGroupLabel(listed.group),
        unitOf(listed.fact),
        listed.fact.field.description,
      ],
    };
  }

  const searching = $derived(query.trim().length > 0);
  const foundPresets = $derived(
    searching
      ? findPresets(
          query,
          [...first, ...others].flatMap((s) => s.choices),
          (choice) => {
            const words = factWords(choice.listed);
            return { name: words.name, other: [...words.other, presetSetHeading(choice.set)] };
          }
        )
      : []
  );
  const foundFacts = $derived(searching ? findMeasures(query, catalogue.facts, factWords) : []);

  function presetRule(choice: PresetChoice): string {
    const { preset, listed } = choice;
    const rule = goalRule({
      unit: listed.fact.field.unit,
      glucose: listed.fact.glucose,
      comparison: preset.comparison,
      value: preset.value,
      dueOn: undefined,
    });
    return `${rule}, ${goalWindow(preset.days)}`;
  }

  /** Enter takes the first measure or preset found that the reader can use; the arrow moves into the list. */
  function onkeydown(event: KeyboardEvent) {
    if (event.key === Key.ArrowDown) {
      event.preventDefault();
      list?.querySelector<HTMLElement>("[data-measure]:not(:disabled)")?.focus();
      return;
    }
    if (event.key !== Key.Enter || !searching) return;
    event.preventDefault();
    const preset = foundPresets.find((choice) => unavailable(choice.listed) === null);
    if (preset) return onpreset(preset);
    const fact = foundFacts.find((listed) => unavailable(listed) === null);
    if (fact) onfact(fact.fact);
  }
</script>

{#snippet row(listed: GoalFact, rule: string | null, onpick: () => void, testid: string)}
  {@const fact = listed.fact}
  {@const reason = unavailable(listed)}
  {@const inForce = reason !== null && missingScopeOf(fact, granted) === null}
  {@const reasonId = `${testid}-${fact.dataset}-${fact.field.name}-unavailable`}
  {@const unit = unitOf(fact)}
  <li>
    <Item.Root
      variant="ghost"
      size="sm"
      class="w-full text-left"
      onclick={onpick}
      disabled={reason !== null}
      aria-describedby={reason ? reasonId : undefined}
      data-testid={testid}
      data-measure
    >
      <Item.Content>
        <Item.Title>
          {fact.field.label}
          {#if !rule && unit}
            <span class="text-xs font-normal text-muted-foreground">{unit}</span>
          {/if}
        </Item.Title>
        {#if rule}
          <Item.Description>{rule}</Item.Description>
        {:else if searching}
          <Item.Description
            >{sectionLabel(listed.section)} · {signalGroupLabel(listed.group)}</Item.Description
          >
        {/if}
      </Item.Content>
      {#if inForce}
        <Item.Actions>
          <span class="text-xs text-muted-foreground" aria-hidden="true">In force</span>
        </Item.Actions>
      {/if}
    </Item.Root>
    {#if reason}
      <!-- A goal in force is marked on the row; its sentence is for a screen reader. -->
      <p
        id={reasonId}
        class={inForce ? "sr-only" : "px-3 pb-2 text-xs text-pretty"}
        data-testid="goal-unavailable"
      >
        {reason}
      </p>
    {/if}
  </li>
{/snippet}

{#snippet presetList(choices: PresetChoice[])}
  <ul>
    {#each choices as choice (choice.set.id + factKey(choice.listed.fact))}
      {@render row(choice.listed, presetRule(choice), () => onpreset(choice), "goal-preset")}
    {/each}
  </ul>
{/snippet}

{#snippet closedSection(
  heading: string,
  count: number,
  name: string,
  body: Snippet
)}
  <div class="border-t border-border pt-2">
    <Collapsible.Root>
      <Collapsible.Trigger>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          <Button
            {...props}
            variant="ghost"
            size="touch-sm"
            class="group w-full justify-start"
            data-section={name}
          >
            <ChevronRight
              class="transition-transform group-data-[state=open]:rotate-90 motion-reduce:transition-none"
              aria-hidden="true"
            />
            {heading}
            <span class="ml-auto text-xs text-muted-foreground tabular-nums">{count}</span>
          </Button>
        {/snippet}
      </Collapsible.Trigger>
      <Collapsible.Content class="space-y-3 pt-1">
        {@render body()}
      </Collapsible.Content>
    </Collapsible.Root>
  </div>
{/snippet}

<div class="flex min-h-0 flex-1 flex-col gap-3 p-4" data-testid="goal-facts">
  {#if catalogue.historyLimited}
    <p class="rounded-lg border px-3 py-2 text-sm" data-testid="goal-history-limited">
      Your access includes only the last 24 hours. This page cannot show the value now for a goal.
    </p>
  {/if}
  <InputGroup.Root>
    <InputGroup.Addon>
      <Search aria-hidden="true" />
    </InputGroup.Addon>
    <InputGroup.Input
      type="search"
      placeholder="Name, unit or kind of data"
      aria-label="Find a measure"
      aria-describedby="goal-measures-found"
      bind:value={query}
      {onkeydown}
      data-testid="goal-search"
    />
  </InputGroup.Root>
  <p id="goal-measures-found" class="sr-only" aria-live="polite">
    {searching
      ? plural(foundPresets.length + foundFacts.length, ["# result.", "# results."])
      : ""}
  </p>

  <div class="space-y-4" bind:this={list}>
    {#if searching}
      {#if foundPresets.length + foundFacts.length === 0}
        <p class="px-3 py-4 text-sm text-muted-foreground" data-testid="goal-search-none">
          No measure has that name. Try a different word.
        </p>
      {/if}
      {#if foundPresets.length > 0}
        <section class="space-y-1" aria-labelledby="goal-found-presets">
          <h3 id="goal-found-presets" class="px-3 text-xs font-medium text-muted-foreground">
            Consensus goals
          </h3>
          {@render presetList(foundPresets)}
        </section>
      {/if}
      {#if foundFacts.length > 0}
        <section class="space-y-1" aria-labelledby="goal-found-measures">
          <h3 id="goal-found-measures" class="px-3 text-xs font-medium text-muted-foreground">
            Measures
          </h3>
          <ul>
            {#each foundFacts as listed (factKey(listed.fact))}
              {@render row(listed, null, () => onfact(listed.fact), "goal-fact")}
            {/each}
          </ul>
        </section>
      {/if}
    {:else}
      {#each first as { set, choices } (set.id)}
        <section class="space-y-1" aria-labelledby="goal-set-{set.id}">
          <div class="px-3">
            <h3 id="goal-set-{set.id}" class="text-sm font-medium">{presetSetHeading(set)}</h3>
            <p class="text-xs text-muted-foreground">{presetSource(set)}</p>
          </div>
          {@render presetList(choices)}
        </section>
      {/each}

      <section class="space-y-1" aria-labelledby="goal-all-measures">
        <h3 id="goal-all-measures" class="px-3 text-sm font-medium">All measures</h3>
        {#each sections as section (section.id)}
          {#snippet groups()}
            {#each section.groups as group (group.id)}
              <section class="space-y-1" aria-labelledby="goal-group-{section.id}-{group.id}">
                <h4
                  id="goal-group-{section.id}-{group.id}"
                  class="px-3 text-xs font-medium text-muted-foreground"
                >
                  {signalGroupLabel(group.id)}
                </h4>
                <ul>
                  {#each group.facts as listed (factKey(listed.fact))}
                    {@render row(listed, null, () => onfact(listed.fact), "goal-fact")}
                  {/each}
                </ul>
              </section>
            {/each}
          {/snippet}
          {@render closedSection(sectionLabel(section.id), section.count, section.id, groups)}
        {/each}
      </section>

      {#if others.length > 0}
        {#snippet otherSets()}
          {#each others as { set, choices } (set.id)}
            <section class="space-y-1" aria-labelledby="goal-set-{set.id}">
              <div class="px-3">
                <h4 id="goal-set-{set.id}" class="text-xs font-medium text-muted-foreground">
                  {presetSetHeading(set)}
                </h4>
                <p class="text-xs text-muted-foreground">{presetSource(set)}</p>
              </div>
              {@render presetList(choices)}
            </section>
          {/each}
        {/snippet}
        {@render closedSection(
          "Consensus goals for other target groups",
          others.reduce((n, s) => n + s.choices.length, 0),
          "other-groups",
          otherSets
        )}
      {/if}
    {/if}
  </div>
</div>
