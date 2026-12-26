<script lang="ts" module>
  import type { PeopleViewSummary } from "@nocturne/api-client";
  import type { SaveAsNew } from "./people-views.svelte.js";

  /** The viewer's saved views, where the control lists them above the filters. */
  export interface ViewsControl {
    /** The viewer's views, in their own order. */
    views: PeopleViewSummary[];
    open: PeopleViewSummary | undefined;
    /** The open view shows changes that are not saved. */
    changed: boolean;
    saving: boolean;
    /** False where the demo refuses a change to the views. */
    canKeep: boolean;
    saveAsNew: SaveAsNew;
    /** The most views the viewer may hold. */
    limit: number;
    /** Why the views are not read: their read runs, or it failed. Null once they are read. */
    unread: "loading" | "failed" | null;
    onOpen: (viewId: string) => void;
    onSaveAsNew: () => void;
    onSave: () => void;
    onDiscard: () => void;
    onManage: () => void;
  }
</script>

<script lang="ts">
  import { tick, type Snippet } from "svelte";
  import { getFlagRuleFacts } from "#lib/api/generated/flagRules.generated.remote.js";
  import { getMyTeams } from "#lib/api/generated/teams.generated.remote.js";
  import {
    PeopleFilterKind,
    type PeopleFilter,
    type StaffGroup,
    type TherapyType,
  } from "@nocturne/api-client";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import Bookmark from "@lucide/svelte/icons/bookmark";
  import BookmarkPlus from "@lucide/svelte/icons/bookmark-plus";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import ListFilter from "@lucide/svelte/icons/list-filter";
  import Save from "@lucide/svelte/icons/save";
  import Settings2 from "@lucide/svelte/icons/settings-2";
  import FlagRuleForm from "./FlagRuleForm.svelte";
  import GroupName from "./GroupName.svelte";
  import { findFact } from "./flag-rule-form.js";
  import { THERAPY_TYPES, filterSentence, therapyLabel } from "./people-filter-text.svelte.js";
  import { MAX_FILTERS, factFilterOf, hasFilter } from "./people-query.js";
  import { saveAsNewReason } from "./people-views.svelte.js";

  interface Props {
    filters: PeopleFilter[];
    /** The viewer's groups, undefined until they load. */
    groups: StaffGroup[] | undefined;
    onChange: (filters: PeopleFilter[]) => void;
    /** The saved views the control opens and saves. Without them it only adds filters. */
    views?: ViewsControl;
    /** Controls on the control's line, before it. */
    before?: Snippet;
    /** Controls on the control's line, after it. */
    after?: Snippet;
  }

  const { filters, groups, onChange, views, before, after }: Props = $props();
  const editorId = $props.id();

  type Choice =
    | "fact"
    | "age-at-least"
    | "age-at-most"
    | "therapy"
    | "flagged"
    | "goal-not-met"
    | "no-goals"
    | "direct"
    | "team"
    | "group";

  const CHOICES: Choice[] = [
    "fact",
    "age-at-least",
    "age-at-most",
    "therapy",
    "flagged",
    "goal-not-met",
    "no-goals",
    "direct",
    "team",
    "group",
  ];

  function choiceLabel(choice: Choice): string {
    switch (choice) {
      case "fact":
        return "A figure of their data";
      case "age-at-least":
        return "Age at least";
      case "age-at-most":
        return "Age at most";
      case "therapy":
        return "Therapy type";
      case "flagged":
        return "Flagged only";
      case "goal-not-met":
        return "A goal is not met";
      case "no-goals":
        return "No goals set";
      case "direct":
        return "Followed directly";
      case "team":
        return "Followed through a team";
      default:
        return "In a group";
    }
  }

  /** The kind of filter the editor is open for. */
  let choice = $state<Choice | null>(null);
  let years = $state<number | null>(null);
  let therapyTypes = $state<TherapyType[]>([]);
  let teamId = $state("");
  let groupId = $state("");
  let trigger = $state<HTMLElement | null>(null);
  let editor = $state<HTMLElement>();
  /** The menu closed to open the editor, which takes the focus in place of the menu's button. */
  let focusEditor = false;

  const atLimit = $derived(filters.length >= MAX_FILTERS);
  const limitReason = $derived(
    `You have ${MAX_FILTERS} filters, the maximum. Remove a filter to add a new filter.`
  );
  const needsFacts = $derived(
    choice === "fact" || filters.some((filter) => filter.kind === PeopleFilterKind.Fact)
  );
  const needsTeams = $derived(
    choice === "team" || filters.some((filter) => filter.kind === PeopleFilterKind.SourceTeam)
  );
  const factsQuery = $derived(needsFacts ? getFlagRuleFacts() : null);
  const teamsQuery = $derived(needsTeams ? getMyTeams() : null);
  const teams = $derived(teamsQuery?.current?.items ?? []);

  const factsFailed = $derived(!!factsQuery?.error && !factsQuery.current);

  const listedViews = $derived(
    (views?.views ?? []).flatMap((summary) =>
      summary.view.id ? [{ summary, id: summary.view.id }] : []
    )
  );

  function entryIn<T extends { id?: string }>(
    list: readonly T[] | undefined,
    id: string | undefined
  ) {
    if (list === undefined) return undefined;
    return list.find((entry) => entry.id === id) ?? null;
  }

  function factOf(filter: PeopleFilter) {
    const facts = factsQuery?.current?.facts;
    if (!facts) return factsFailed ? null : undefined;
    return findFact(facts, filter.dataset, filter.field) ?? null;
  }

  function sentenceOf(filter: PeopleFilter): string {
    const team = entryIn(teamsQuery?.current?.items, filter.teamId);
    return filterSentence(filter, {
      fact: factOf(filter),
      teamName: team === undefined ? undefined : (team?.name ?? null),
      group: entryIn(groups, filter.groupId),
    });
  }

  function groupOfFilter(filter: PeopleFilter) {
    return filter.kind === PeopleFilterKind.InGroup ? entryIn(groups, filter.groupId) : undefined;
  }

  /** The whole filter of each kind that takes no value. */
  const INSTANT: Partial<Record<Choice, PeopleFilter>> = {
    flagged: { kind: PeopleFilterKind.Flagged },
    direct: { kind: PeopleFilterKind.SourceDirect },
    "goal-not-met": { kind: PeopleFilterKind.GoalNotMet },
    "no-goals": { kind: PeopleFilterKind.NoGoals },
  };

  /** A kind that takes no value has one filter, which the list holds already. */
  function isActive(kind: Choice): boolean {
    const whole = INSTANT[kind];
    return !!whole && hasFilter(filters, whole);
  }

  const unreadReason = $derived(
    views?.unread === "loading"
      ? "Loading your views…"
      : views?.unread === "failed"
        ? "Your views did not load."
        : undefined
  );

  /**
   * Adds the filter of a kind that takes no value, or opens the editor for the value of any other
   * kind.
   */
  function start(next: Choice) {
    const whole = INSTANT[next];
    if (whole) {
      choice = null;
      if (!isActive(next)) onChange([...filters, whole]);
      return;
    }
    choice = next;
    years = null;
    therapyTypes = [];
    teamId = "";
    groupId = "";
    focusEditor = true;
  }

  function close() {
    choice = null;
    void tick().then(() => trigger?.focus());
  }

  function add(filter: PeopleFilter) {
    onChange([...filters, filter]);
    close();
  }

  function remove(index: number) {
    onChange(filters.toSpliced(index, 1));
  }

  function afterMenuClose(event: Event) {
    if (!focusEditor) return;
    focusEditor = false;
    event.preventDefault();
    void tick().then(() => editor?.focus());
  }

  const yearsValid = $derived(
    years != null && Number.isInteger(years) && years >= 0 && years <= 120
  );

  function filterOfChoice(): PeopleFilter | null {
    switch (choice) {
      case "age-at-least":
        return yearsValid && years != null ? { kind: PeopleFilterKind.AgeAtLeast, years } : null;
      case "age-at-most":
        return yearsValid && years != null ? { kind: PeopleFilterKind.AgeAtMost, years } : null;
      case "therapy":
        return therapyTypes.length > 0 ? { kind: PeopleFilterKind.Therapy, therapyTypes } : null;
      case "team":
        return teamId ? { kind: PeopleFilterKind.SourceTeam, teamId } : null;
      case "group":
        return groupId ? { kind: PeopleFilterKind.InGroup, groupId } : null;
      default:
        return null;
    }
  }

  const chosen = $derived(filterOfChoice());

  function submit(event: SubmitEvent) {
    event.preventDefault();
    if (chosen) add(chosen);
  }

  function toggleTherapy(type: TherapyType, checked: boolean) {
    therapyTypes = checked
      ? THERAPY_TYPES.filter((each) => each === type || therapyTypes.includes(each))
      : therapyTypes.filter((each) => each !== type);
  }
</script>

{#snippet viewName(summary: PeopleViewSummary)}
  <span>{summary.view.name}</span>
  {#if summary.groupGone || summary.teamGone}
    <span aria-hidden="true">·</span>
    <span>
      {#if summary.groupGone && summary.teamGone}
        Group gone, no one through team
      {:else if summary.groupGone}
        Group gone
      {:else}
        No one through team
      {/if}
    </span>
  {/if}
{/snippet}

<div class="space-y-3" data-testid="people-filters">
  <div class="flex flex-wrap items-center gap-2">
    {@render before?.()}
    <DropdownMenu.Root>
      <DropdownMenu.Trigger>
        {#snippet child({ props })}
          <Button
            {...props}
            bind:ref={trigger}
            variant="outline"
            size="sm"
            data-testid="people-filter-menu"
          >
            <ListFilter aria-hidden="true" />
            {views ? "Filter" : "Add a filter"}
            <ChevronDown aria-hidden="true" />
          </Button>
        {/snippet}
      </DropdownMenu.Trigger>
      <DropdownMenu.Content align="start" class="w-72" onCloseAutoFocus={afterMenuClose}>
        {#if views}
          {#if listedViews.length > 0}
            <DropdownMenu.RadioGroup
              value={views.open?.view.id ?? ""}
              onValueChange={(viewId) => viewId && views.onOpen(viewId)}
            >
              <DropdownMenu.GroupHeading>Saved views</DropdownMenu.GroupHeading>
              {#each listedViews as { summary, id } (id)}
                <DropdownMenu.RadioItem value={id}>
                  {@render viewName(summary)}
                </DropdownMenu.RadioItem>
              {/each}
            </DropdownMenu.RadioGroup>
          {:else}
            <DropdownMenu.Group>
              <DropdownMenu.GroupHeading>Saved views</DropdownMenu.GroupHeading>
              <p class="px-2 py-1.5 text-sm text-muted-foreground" data-testid="people-views-none">
                {unreadReason ?? "You have no views."}
              </p>
            </DropdownMenu.Group>
          {/if}
          <DropdownMenu.Separator />
        {/if}
        {#if atLimit}
          <DropdownMenu.Item disabled reason={limitReason}>
            <ListFilter aria-hidden="true" />
            Add a filter
          </DropdownMenu.Item>
        {:else}
          <DropdownMenu.Group>
            {#if views}
              <DropdownMenu.GroupHeading>Add a filter</DropdownMenu.GroupHeading>
            {/if}
            {#each CHOICES as each (each)}
              {@const active = isActive(each)}
              <DropdownMenu.Item
                disabled={active}
                reason={active ? "This filter is active." : undefined}
                onSelect={() => start(each)}
              >
                {choiceLabel(each)}
              </DropdownMenu.Item>
            {/each}
          </DropdownMenu.Group>
        {/if}
        {#if views}
          <DropdownMenu.Separator />
          {#if views.open && views.changed}
            <DropdownMenu.Item
              disabled={!views.canKeep || views.saving}
              reason={views.canKeep ? undefined : "You cannot save views in the demo."}
              onSelect={views.onSave}
            >
              <Save aria-hidden="true" />
              Save changes
            </DropdownMenu.Item>
          {/if}
          <DropdownMenu.Item
            disabled={views.saveAsNew !== "ready"}
            reason={saveAsNewReason(views.saveAsNew, views.limit)}
            onSelect={views.onSaveAsNew}
          >
            <BookmarkPlus aria-hidden="true" />
            Save as new view
          </DropdownMenu.Item>
          <DropdownMenu.Item
            disabled={!views.canKeep || !!unreadReason}
            reason={views.canKeep ? unreadReason : "You cannot change views in the demo."}
            onSelect={views.onManage}
          >
            <Settings2 aria-hidden="true" />
            Manage views
          </DropdownMenu.Item>
        {/if}
      </DropdownMenu.Content>
    </DropdownMenu.Root>
    {@render after?.()}
  </div>
  {#if atLimit && !choice}
    <p class="text-sm text-muted-foreground" data-testid="people-filters-limit">{limitReason}</p>
  {/if}
  {#if filters.length > 0 || views?.open}
    <div class="flex flex-wrap items-center gap-2" data-testid="people-filter-line">
      {#if views?.open}
        <span
          class="flex min-w-0 items-center gap-1.5 text-sm font-medium"
          data-testid="people-view-open"
        >
          <Bookmark class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          <span class="sr-only">View:</span>
          <span class="truncate">{views.open.view.name}</span>
        </span>
      {/if}
      {#if filters.length > 0}
        <ul class="flex min-w-0 flex-wrap gap-2" aria-label="Filters">
          {#each filters as filter, index (index)}
            {@const sentence = sentenceOf(filter)}
            {@const group = groupOfFilter(filter)}
            <li>
              <Badge
                variant="secondary"
                data-testid="people-filter"
                onremove={() => remove(index)}
                removeLabel="Remove the filter: {sentence}"
              >
                {#if group}
                  In the group <GroupName {group} />
                {:else}
                  {sentence}
                {/if}
              </Badge>
            </li>
          {/each}
        </ul>
      {/if}
      {#if views?.open && views.changed}
        <span class="text-sm text-muted-foreground" data-testid="people-view-unsaved">
          Changes not saved
        </span>
        <Button size="xs" disabled={views.saving || !views.canKeep} onclick={views.onSave}>
          Save changes
        </Button>
        <Button variant="ghost" size="xs" disabled={views.saving} onclick={views.onDiscard}>
          Discard changes
        </Button>
      {/if}
    </div>
    {#if views?.open && views.changed && !views.canKeep}
      <p class="text-sm text-muted-foreground" data-testid="people-views-demo">
        You cannot save views in the demo.
      </p>
    {/if}
  {/if}
  {#if factsFailed && filters.some((filter) => filter.kind === PeopleFilterKind.Fact)}
    <div class="flex flex-wrap items-center gap-2" data-testid="people-filter-facts-failed">
      <p class="text-sm text-muted-foreground">
        The list of figures did not load. The data filters show no values.
      </p>
      <Button variant="outline" size="sm" onclick={() => factsQuery?.refresh()}>Try again</Button>
    </div>
  {/if}

  {#if choice}
    <div
      id={editorId}
      bind:this={editor}
      tabindex="-1"
      role="group"
      aria-labelledby="{editorId}-title"
      class="space-y-3 rounded-lg border p-3 outline-none"
      data-testid="people-filter-editor"
    >
      <div class="space-y-1">
        <p id="{editorId}-title" class="text-sm font-medium">{choiceLabel(choice)}</p>
        <p class="text-sm text-muted-foreground">
          Filters combine with AND: the list shows a person only if the person matches all the
          filters.
        </p>
      </div>

      {#if choice === "fact"}
        {#if factsQuery?.error}
          <p class="text-sm text-muted-foreground">The list of figures did not load.</p>
          <Button variant="outline" size="sm" onclick={() => factsQuery?.refresh()}>
            Try again
          </Button>
        {:else if !factsQuery?.current}
          <p class="text-sm text-muted-foreground">Loading…</p>
        {:else}
          <FlagRuleForm
            mode="filter"
            facts={factsQuery.current.facts ?? []}
            presets={factsQuery.current.presets ?? []}
            initial={null}
            busy={false}
            onSave={(request) => add(factFilterOf(request))}
            onCancel={close}
          />
        {/if}
      {:else}
        <form class="space-y-3" onsubmit={submit}>
          {#if choice === "age-at-least" || choice === "age-at-most"}
            <div class="space-y-1">
              <Label for="{editorId}-years">Age in years</Label>
              <Input
                id="{editorId}-years"
                type="number"
                min={0}
                max={120}
                step={1}
                class="w-24"
                bind:value={years}
              />
            </div>
          {:else if choice === "therapy"}
            <fieldset class="space-y-2">
              <legend class="text-sm font-medium">Therapy type, any of</legend>
              {#each THERAPY_TYPES as type (type)}
                <div class="flex items-center gap-2">
                  <Checkbox
                    id="{editorId}-therapy-{type}"
                    checked={therapyTypes.includes(type)}
                    onCheckedChange={(checked) => toggleTherapy(type, checked === true)}
                  />
                  <Label for="{editorId}-therapy-{type}">{therapyLabel(type)}</Label>
                </div>
              {/each}
            </fieldset>
          {:else if choice === "team"}
            {#if teamsQuery?.error}
              <p class="text-sm text-muted-foreground">Your teams did not load.</p>
            {:else if !teamsQuery?.current}
              <p class="text-sm text-muted-foreground">Loading…</p>
            {:else if teams.length === 0}
              <p class="text-sm text-muted-foreground">You are not in a team.</p>
            {:else}
              <div class="space-y-1">
                <Label for="{editorId}-team">Team</Label>
                <Select.Root type="single" bind:value={teamId}>
                  <Select.Trigger id="{editorId}-team" class="w-64">
                    {teams.find((team) => team.id === teamId)?.name ?? "Choose a team"}
                  </Select.Trigger>
                  <Select.Content>
                    {#each teams as team (team.id)}
                      <Select.Item value={team.id ?? ""} label={team.name ?? ""} />
                    {/each}
                  </Select.Content>
                </Select.Root>
              </div>
            {/if}
          {:else if choice === "group"}
            {#if !groups || groups.length === 0}
              <p class="text-sm text-muted-foreground">You are not in a group.</p>
            {:else}
              <div class="space-y-1">
                <Label for="{editorId}-group">Group</Label>
                <Select.Root type="single" bind:value={groupId}>
                  {@const picked = groups.find((group) => group.id === groupId)}
                  <Select.Trigger id="{editorId}-group" class="w-64">
                    {#if picked}
                      <span><GroupName group={picked} /></span>
                    {:else}
                      Choose a group
                    {/if}
                  </Select.Trigger>
                  <Select.Content>
                    {#each groups as group (group.id)}
                      <Select.Item value={group.id ?? ""} label={group.name ?? ""}>
                        <span><GroupName {group} /></span>
                      </Select.Item>
                    {/each}
                  </Select.Content>
                </Select.Root>
              </div>
            {/if}
          {/if}
          <div class="flex gap-2">
            <Button type="submit" size="sm" disabled={!chosen}>Add filter</Button>
            <Button type="button" variant="ghost" size="sm" onclick={close}>Cancel</Button>
          </div>
        </form>
      {/if}
    </div>
  {/if}
</div>
