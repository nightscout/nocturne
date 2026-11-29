<script lang="ts" module>
  /** Whether the list can be saved as a new view, or what stops it: nothing to keep, the limit, or the demo. */
  export type SaveAsNew = "ready" | "nothing" | "limit" | "demo";
</script>

<script lang="ts">
  import type { Snippet } from "svelte";
  import type { PeopleViewSummary, StaffGroup } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import Bookmark from "@lucide/svelte/icons/bookmark";
  import BookmarkPlus from "@lucide/svelte/icons/bookmark-plus";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import Settings2 from "@lucide/svelte/icons/settings-2";
  import GroupName from "./GroupName.svelte";
  import { EVERYONE, tabOfValue, tabValue, type PeopleTab } from "./people-tab.js";

  interface Props {
    /** The viewer's groups, in the API's order. */
    groups: StaffGroup[];
    /** The viewer's views, in their own order. */
    views: PeopleViewSummary[];
    tab: PeopleTab;
    onChange: (tab: PeopleTab) => void;
    saveAsNew: SaveAsNew;
    /** The most views the viewer may hold. */
    viewLimit: number;
    onSaveAsNew: () => void;
    canManageViews: boolean;
    onManageViews: () => void;
    /** What the open tab lists. */
    children: Snippet;
  }

  const {
    groups,
    views,
    tab,
    onChange,
    saveAsNew,
    viewLimit,
    onSaveAsNew,
    canManageViews,
    onManageViews,
    children,
  }: Props = $props();

  const uid = $props.id();
  const panelId = `${uid}-panel`;
  const triggerId = (value: string) => `${uid}-tab-${value}`;

  const everyone = tabValue(EVERYONE);
  const listedGroups = $derived(groups.filter((group): group is StaffGroup & { id: string } => !!group.id));
  const listedViews = $derived(
    views.flatMap((summary) => (summary.view.id ? [{ summary, value: tabValue({ kind: "view", id: summary.view.id }) }] : []))
  );
  const current = $derived(tabValue(tab));
  // Everyone is a tab whenever a view can be open, so the viewer can always return to it.
  const hasTabs = $derived(listedGroups.length > 0 || listedViews.length > 0);
  const tabSelected = $derived(
    current === everyone || listedGroups.some((group) => tabValue({ kind: "group", id: group.id }) === current)
  );
  const openView = $derived(listedViews.find((entry) => entry.value === current)?.summary);

  /** The one tab in the tab order while none is selected: the last one focused, else Everyone. */
  let roving = $state(everyone);
  const rovingValue = $derived(
    listedGroups.some((group) => tabValue({ kind: "group", id: group.id }) === roving) ? roving : everyone
  );
  /** With no tab selected, as while a view is open, a tab is focused without opening it, and only one is tabbable. */
  const tabindexOf = (value: string) => (tabSelected ? undefined : value === rovingValue ? 0 : -1);

  let list = $state<HTMLElement | null>(null);
  /** The tabs do not fit on the line, so one select stands in for them and the views. */
  let collapsed = $state(false);

  // The line of tabs stays laid out, hidden, while the select stands in for it, so its width is measured the
  // same either way and the choice does not flip back and forth.
  $effect(() => {
    const element = list;
    if (!element) {
      collapsed = false;
      return;
    }
    void listedGroups;
    void openView;
    const measure = () => (collapsed = element.scrollWidth > element.clientWidth + 1);
    const observer = new ResizeObserver(measure);
    observer.observe(element);
    if (element.parentElement) observer.observe(element.parentElement);
    measure();
    return () => observer.disconnect();
  });

  const currentName = $derived.by(() => {
    if (openView) return openView.view.name ?? "";
    const group = tab.kind === "group" ? listedGroups.find((each) => each.id === tab.id) : undefined;
    return group ? groupLabel(group) : "Everyone";
  });

  const saveReason = $derived(
    saveAsNew === "nothing"
      ? "First add a search, a filter or a sort, or select Review."
      : saveAsNew === "limit"
        ? `You have ${viewLimit} views, the maximum. Delete a view to save a new view.`
        : saveAsNew === "demo"
          ? "You cannot save views in the demo."
          : undefined
  );

  function groupLabel(group: StaffGroup) {
    return group.sharesName ? `${group.name}, ${group.teamName}` : (group.name ?? "");
  }

  function choose(value: string) {
    if (value) onChange(tabOfValue(value));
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

{#snippet viewsMenu(listViews: boolean)}
  <DropdownMenu.Root>
    <DropdownMenu.Trigger>
      {#snippet child({ props })}
        {#if listViews}
          <Button
            {...props}
            variant={openView ? "secondary" : "outline"}
            size="sm"
            class="max-w-72"
            data-testid="people-views-menu"
          >
            <Bookmark aria-hidden="true" />
            {#if openView}
              <span class="sr-only">Views:</span>
              <span class="truncate">{openView.view.name}</span>
            {:else}
              Views
            {/if}
            <ChevronDown aria-hidden="true" />
          </Button>
        {:else}
          <Button
            {...props}
            variant="outline"
            size="icon-sm"
            aria-label="Save or manage views"
            data-testid="people-views-actions"
          >
            <Bookmark aria-hidden="true" />
          </Button>
        {/if}
      {/snippet}
    </DropdownMenu.Trigger>
    <DropdownMenu.Content align="start" class="w-72">
      {#if listViews}
        {#if listedViews.length > 0}
          <DropdownMenu.RadioGroup value={openView ? current : ""} onValueChange={choose}>
            <DropdownMenu.GroupHeading>Your views</DropdownMenu.GroupHeading>
            {#each listedViews as { summary, value } (value)}
              <DropdownMenu.RadioItem {value}>
                {@render viewName(summary)}
              </DropdownMenu.RadioItem>
            {/each}
          </DropdownMenu.RadioGroup>
        {:else}
          <p class="px-2 py-1.5 text-sm text-muted-foreground">You have no views.</p>
        {/if}
        <DropdownMenu.Separator />
      {/if}
      <DropdownMenu.Item disabled={saveAsNew !== "ready"} reason={saveReason} onSelect={onSaveAsNew}>
        <BookmarkPlus aria-hidden="true" />
        Save as new view
      </DropdownMenu.Item>
      {#if listedViews.length > 0}
        <DropdownMenu.Item
          disabled={!canManageViews}
          reason={canManageViews ? undefined : "You cannot change views in the demo."}
          onSelect={onManageViews}
        >
          <Settings2 aria-hidden="true" />
          Manage views
        </DropdownMenu.Item>
      {/if}
    </DropdownMenu.Content>
  </DropdownMenu.Root>
{/snippet}

<div class="space-y-4">
  {#if hasTabs}
    <div class="relative">
      <Tabs.Root
        value={tabSelected ? current : ""}
        onValueChange={choose}
        activationMode={tabSelected ? "automatic" : "manual"}
      >
        <div
          class={["flex min-h-9 items-center gap-2", collapsed && "invisible absolute inset-x-0 top-0"]}
          inert={collapsed}
          data-testid="people-tabs-line"
        >
          <Tabs.List variant="row" bind:ref={list} aria-label="Lists of people">
            <Tabs.Trigger
              value={everyone}
              id={triggerId(everyone)}
              aria-controls={panelId}
              tabindex={tabindexOf(everyone)}
              onfocus={() => (roving = everyone)}
            >
              Everyone
            </Tabs.Trigger>
            {#each listedGroups as group (group.id)}
              {@const value = tabValue({ kind: "group", id: group.id })}
              <Tabs.Trigger
                {value}
                id={triggerId(value)}
                aria-controls={panelId}
                aria-label={group.sharesName ? groupLabel(group) : undefined}
                tabindex={tabindexOf(value)}
                onfocus={() => (roving = value)}
              >
                <GroupName {group} />
              </Tabs.Trigger>
            {/each}
          </Tabs.List>
          {@render viewsMenu(true)}
        </div>
      </Tabs.Root>
      {#if collapsed}
        <div class="flex min-h-9 items-center gap-2" data-testid="people-tabs-select">
          <Select.Root type="single" value={current} onValueChange={choose}>
            <Select.Trigger size="sm" class="min-w-0 flex-1">
              <span class="text-muted-foreground">List:</span>
              <span class="min-w-0 flex-1 truncate text-left">{currentName}</span>
            </Select.Trigger>
            <Select.Content>
              <Select.Group>
                <Select.GroupHeading>Groups</Select.GroupHeading>
                <Select.Item value={everyone} label="Everyone" />
                {#each listedGroups as group (group.id)}
                  <Select.Item value={tabValue({ kind: "group", id: group.id })} label={groupLabel(group)}>
                    <GroupName {group} />
                  </Select.Item>
                {/each}
              </Select.Group>
              {#if listedViews.length > 0}
                <Select.Separator />
                <Select.Group>
                  <Select.GroupHeading>Your views</Select.GroupHeading>
                  {#each listedViews as { summary, value } (value)}
                    <Select.Item {value} label={summary.view.name ?? ""}>
                      {@render viewName(summary)}
                    </Select.Item>
                  {/each}
                </Select.Group>
              {/if}
            </Select.Content>
          </Select.Root>
          {@render viewsMenu(false)}
        </div>
      {/if}
    </div>
  {:else}
    {@render viewsMenu(true)}
  {/if}
  <div
    id={panelId}
    role={hasTabs && tabSelected && !collapsed ? "tabpanel" : undefined}
    aria-labelledby={hasTabs && tabSelected && !collapsed ? triggerId(current) : undefined}
    class="space-y-6"
  >
    {@render children()}
  </div>
</div>
