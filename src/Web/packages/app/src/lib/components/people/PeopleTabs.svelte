<script lang="ts">
  import type { Snippet } from "svelte";
  import type { PeopleViewSummary, StaffGroup } from "@nocturne/api-client";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import GroupName from "./GroupName.svelte";
  import { EVERYONE, tabOfValue, tabValue, type PeopleTab } from "./people-tab.js";

  interface Props {
    /** The viewer's groups, in the API's order. */
    groups: StaffGroup[];
    /** The viewer's views, which the filter control lists. */
    views: PeopleViewSummary[];
    tab: PeopleTab;
    onChange: (tab: PeopleTab) => void;
    /** What the open tab lists. */
    children: Snippet;
  }

  const { groups, views, tab, onChange, children }: Props = $props();

  const uid = $props.id();
  const panelId = `${uid}-panel`;
  const triggerId = (value: string) => `${uid}-tab-${value}`;

  const everyone = tabValue(EVERYONE);
  const listedGroups = $derived(
    groups.filter((group): group is StaffGroup & { id: string } => !!group.id)
  );
  const current = $derived(tabValue(tab));
  // Everyone is a tab whenever a view can be open, so the viewer can always return to it.
  const hasTabs = $derived(listedGroups.length > 0 || views.length > 0);
  const tabSelected = $derived(
    current === everyone ||
      listedGroups.some((group) => tabValue({ kind: "group", id: group.id }) === current)
  );
  const openView = $derived(
    tab.kind === "view" ? views.find((summary) => summary.view.id === tab.id) : undefined
  );

  /** The one tab in the tab order while none is selected: the last one focused, else Everyone. */
  let roving = $state(everyone);
  const rovingValue = $derived(
    listedGroups.some((group) => tabValue({ kind: "group", id: group.id }) === roving)
      ? roving
      : everyone
  );
  /**
   * With no tab selected, as while a view is open, a tab is focused without opening it, and only
   * one is tabbable.
   */
  const tabindexOf = (value: string) => (tabSelected ? undefined : value === rovingValue ? 0 : -1);

  let list = $state<HTMLElement | null>(null);
  /** The tabs do not fit on the line, so one select stands in for them. */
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
    const measure = () => (collapsed = element.scrollWidth > element.clientWidth + 1);
    const observer = new ResizeObserver(measure);
    observer.observe(element);
    if (element.parentElement) observer.observe(element.parentElement);
    measure();
    return () => observer.disconnect();
  });

  const currentName = $derived.by(() => {
    if (openView) return openView.view.name ?? "";
    const group =
      tab.kind === "group" ? listedGroups.find((each) => each.id === tab.id) : undefined;
    return group ? groupLabel(group) : "Everyone";
  });

  function groupLabel(group: StaffGroup) {
    return group.sharesName ? `${group.name}, ${group.teamName}` : (group.name ?? "");
  }

  function choose(value: string) {
    if (value) onChange(tabOfValue(value));
  }
</script>

<div class="space-y-4">
  {#if hasTabs}
    <div class="relative">
      <Tabs.Root
        value={tabSelected ? current : ""}
        onValueChange={choose}
        activationMode={tabSelected ? "automatic" : "manual"}
      >
        <div
          class={[
            "flex min-h-9 items-center gap-2",
            collapsed && "invisible absolute inset-x-0 top-0",
          ]}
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
              <Select.Item value={everyone} label="Everyone" />
              {#each listedGroups as group (group.id)}
                <Select.Item
                  value={tabValue({ kind: "group", id: group.id })}
                  label={groupLabel(group)}
                >
                  <GroupName {group} />
                </Select.Item>
              {/each}
            </Select.Content>
          </Select.Root>
        </div>
      {/if}
    </div>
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
