<script lang="ts">
  import { CalendarDate } from "@internationalized/date";
  import { DataTable } from "@nocturne/charts";
  import { readReport } from "@nocturne/charts/core";
  import GlucosePickerCell from "#lib/components/alerts/GlucosePickerCell.svelte";
  import DropZone from "#lib/components/clock-builder/DropZone.svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Calendar } from "#lib/components/ui/calendar/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Progress } from "#lib/components/ui/progress/index.js";
  import { RangeCalendar } from "#lib/components/ui/range-calendar/index.js";
  import { Slider } from "#lib/components/ui/slider/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Toggle } from "#lib/components/ui/toggle/index.js";
  import * as Item from "#lib/components/ui/item/index.js";
  import * as NavigationMenu from "#lib/components/ui/navigation-menu/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import ChoiceCard from "#lib/components/wizard/ChoiceCard.svelte";

  let { on }: { on: boolean } = $props();

  const value = $derived(on ? "a" : "b");
  const { panels } = readReport({
    spec: { version: 1 },
    units: "mg/dl",
    summary: "",
    panels: [
      {
        id: "a",
        kind: "table",
        status: "ok",
        window: { from: 0, to: 1 },
        summary: "",
        fields: [{ name: "a", label: "a", kind: "number" }],
        rows: [{ a: 1 }],
      },
    ],
  })!;
  const month = new CalendarDate(2020, 6, 1);
  const day = (of: number) => month.set({ day: of });
</script>

<!-- One of each control that holds an answer or an amount, `on` or not. -->
<div class="grid w-150 grid-cols-3 items-start gap-5 p-5">
  <div><Checkbox data-testid="checkbox" aria-label="a" checked={on} /></div>
  <div><Switch data-testid="switch" aria-label="a" checked={on} /></div>
  <RadioGroup.Root {value}>
    <RadioGroup.Item data-testid="radio-group-item" value="a" aria-label="a" />
  </RadioGroup.Root>
  <RadioGroup.Root {value}>
    <RadioGroup.Card data-testid="radio-group-card" value="a">a</RadioGroup.Card>
  </RadioGroup.Root>
  <div data-testid="choice-card dot" data-within="[data-choice-dot]">
    <RadioGroup.Root {value}><ChoiceCard value="a">a</ChoiceCard></RadioGroup.Root>
  </div>
  {#each ["default", "outline", "choice"] as const as variant (variant)}
    <div><Toggle {variant} data-testid="toggle {variant}" pressed={on}>a</Toggle></div>
  {/each}
  {#each ["default", "outline", "segmented"] as const as variant (variant)}
    <ToggleGroup.Root type="single" {variant} {value}>
      <ToggleGroup.Item value="a" data-testid="toggle-group-item {variant}">a</ToggleGroup.Item>
      <ToggleGroup.Item value="b">b</ToggleGroup.Item>
    </ToggleGroup.Root>
  {/each}
  {#each ["tabs", "row", "wrap", "tiles", "strip"] as const as variant (variant)}
    <Tabs.Root {value}>
      <Tabs.List {variant}>
        <Tabs.Trigger value="a" data-testid="tabs-trigger {variant}">a</Tabs.Trigger>
        <Tabs.Trigger value="b">b</Tabs.Trigger>
      </Tabs.List>
    </Tabs.Root>
  {/each}
  <div><Button variant="secondary" aria-pressed={on} data-testid="button pressed">a</Button></div>
  <div>
    <Button variant="ghost" aria-current={on ? "page" : undefined} data-testid="button current">
      a
    </Button>
  </div>
  <Item.Root aria-current={on} data-testid="item">a</Item.Root>
  <NavigationMenu.Root>
    <NavigationMenu.List>
      <NavigationMenu.Item>
        <NavigationMenu.Link href="#a" data-active={on} data-testid="navigation-menu-link">
          a
        </NavigationMenu.Link>
      </NavigationMenu.Item>
    </NavigationMenu.List>
  </NavigationMenu.Root>
  <div data-testid="data-table row" data-within="tbody tr">
    <DataTable
      panel={panels[0]}
      format={{ locale: "en", hour12: false, timeZone: "UTC" }}
      onselect={() => {}}
      selected={on ? 0 : null}
    />
  </div>
  <div data-testid="progress"><Progress value={on ? 90 : 10} /></div>
  <div data-testid="progress hatched"><Progress hatched value={on ? 90 : 10} /></div>
  <!-- Without the thumb, which shows the value by itself. -->
  <div
    class="[&_[data-slot=slider-thumb]]:invisible"
    data-testid="slider-track"
    data-within="[data-slot=slider-track]"
  >
    <Slider type="single" value={on ? 90 : 10} max={100} aria-label="a" />
  </div>
  {#each
    [{ selected: on }, { isStart: on }, { isEnd: on }, { inRange: on }] as state (Object.keys(
      state
    )[0])
  }
    <div data-testid="glucose-picker-cell {Object.keys(state)[0]}" data-within="button">
      <GlucosePickerCell date={day(10)} entries={[]} ceiling={300} inMonth {...state} />
    </div>
  {/each}
  <div data-testid="calendar-day" data-within="[data-bits-day][data-value='2020-06-10']">
    <Calendar type="single" placeholder={month} value={on ? day(10) : undefined} />
  </div>
  {#each [10, 11, 12] as of (of)}
    <div
      data-testid="range-calendar-day {of}"
      data-within="[data-bits-day][data-value='2020-06-{of}']"
    >
      <RangeCalendar
        placeholder={month}
        value={on ? { start: day(10), end: day(12) } : undefined}
      />
    </div>
  {/each}
  <!-- A calendar reads which day today is when it is made. -->
  {#key on}
    <div data-testid="calendar-day today" data-within="[data-bits-day][data-value='2020-06-10']">
      <Calendar type="single" placeholder={month} />
    </div>
  {/key}
  <div
    data-testid="range-calendar-day today"
    data-within="[data-bits-day][data-value='2020-06-10']"
  >
    <RangeCalendar placeholder={month} today={day(on ? 10 : 20)} />
  </div>
  <div data-testid="glucose-picker-cell today" data-within="button">
    <GlucosePickerCell date={day(10)} entries={[]} ceiling={300} inMonth isToday={on} />
  </div>
  <div data-testid="clock drop zone" data-within="[role=group]">
    <DropZone
      position="top"
      isActive={on}
      onDragOver={() => {}}
      onDragLeave={() => {}}
      onDrop={() => {}}
    />
  </div>
  <Sidebar.Provider class="min-h-0">
    <Sidebar.Menu>
      <Sidebar.MenuItem>
        <Sidebar.MenuButton isActive={on} data-testid="sidebar-menu-button">a</Sidebar.MenuButton>
        <Sidebar.MenuSub>
          <Sidebar.MenuSubItem>
            <Sidebar.MenuSubButton href="#a" isActive={on} data-testid="sidebar-menu-sub-button">
              a
            </Sidebar.MenuSubButton>
          </Sidebar.MenuSubItem>
        </Sidebar.MenuSub>
      </Sidebar.MenuItem>
    </Sidebar.Menu>
  </Sidebar.Provider>
</div>
