<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Slider } from "#lib/components/ui/slider/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import { Toggle } from "#lib/components/ui/toggle/index.js";
  import * as Accordion from "#lib/components/ui/accordion/index.js";
  import * as Command from "#lib/components/ui/command/index.js";
  import { DisclosureSummary } from "#lib/components/ui/disclosure/index.js";
  import * as InputGroup from "#lib/components/ui/input-group/index.js";
  import * as InputOTP from "#lib/components/ui/input-otp/index.js";
  import * as Item from "#lib/components/ui/item/index.js";
  import * as NavigationMenu from "#lib/components/ui/navigation-menu/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import { RangeCalendar } from "#lib/components/ui/range-calendar/index.js";
  import * as Resizable from "#lib/components/ui/resizable/index.js";
  import { ScrollArea } from "#lib/components/ui/scroll-area/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import ColorSwatchInput from "#lib/components/reports/year-overview/ColorSwatchInput.svelte";
  import TextareaAutosize from "@nocturne/ui/ui/textarea/textarea-autosize.svelte";

  let { code = $bindable("") }: { code?: string } = $props();
</script>

<!-- One of each shared control, far enough apart that no focus mark reaches its neighbor. -->
<div class="grid w-150 grid-cols-3 items-start gap-5 p-5">
  <div><Checkbox data-testid="checkbox" aria-label="a" /></div>
  <div><Checkbox data-testid="checkbox checked" aria-label="a" checked /></div>
  <div><Switch data-testid="switch" aria-label="a" /></div>
  <RadioGroup.Root value="a">
    <RadioGroup.Item data-testid="radio-group-item" value="a" aria-label="a" />
  </RadioGroup.Root>
  <RadioGroup.Root value="a">
    <RadioGroup.Card data-testid="radio-group-card" value="a">a</RadioGroup.Card>
  </RadioGroup.Root>
  <Textarea data-testid="textarea" />
  <TextareaAutosize data-testid="textarea-autosize" />
  <Select.Root type="single">
    <Select.Trigger data-testid="select-trigger">a</Select.Trigger>
  </Select.Root>
  <NavigationMenu.Root>
    <NavigationMenu.List>
      <NavigationMenu.Item>
        <NavigationMenu.Trigger data-testid="navigation-menu-trigger">a</NavigationMenu.Trigger>
      </NavigationMenu.Item>
    </NavigationMenu.List>
  </NavigationMenu.Root>
  <NavigationMenu.Root>
    <NavigationMenu.List>
      <NavigationMenu.Item>
        <NavigationMenu.Link data-testid="navigation-menu-link" href="#a">a</NavigationMenu.Link>
      </NavigationMenu.Item>
    </NavigationMenu.List>
  </NavigationMenu.Root>
  <Accordion.Root type="single">
    <Accordion.Item value="a">
      <Accordion.Trigger data-testid="accordion-trigger">a</Accordion.Trigger>
    </Accordion.Item>
  </Accordion.Root>
  <details><DisclosureSummary data-testid="disclosure-summary">a</DisclosureSummary></details>
  <details class="overflow-hidden">
    <DisclosureSummary variant="row" data-testid="disclosure-summary row">a</DisclosureSummary>
  </details>
  <div><Button data-testid="button">a</Button></div>
  <div><Button variant="outline" data-testid="button outline">a</Button></div>
  <div><Button variant="ghost" size="icon" data-testid="button ghost icon">a</Button></div>
  <div><Button variant="link" size="inline" data-testid="button link">a</Button></div>
  <div><Button href="#a" data-testid="button href">a</Button></div>
  <Input data-testid="input" />
  <Input variant="title" size="heading" data-testid="input title" />
  <Input variant="code" data-testid="input code" />
  <div><Input variant="inline" data-testid="input inline" /></div>
  <InputGroup.Root><InputGroup.Input data-testid="input-group-input" /></InputGroup.Root>
  <InputOTP.Root maxlength={2} bind:value={code} inputId="otp" data-testid="input-otp">
    {#snippet children({ cells })}
      <InputOTP.Group>
        {#each cells as cell, i (i)}<InputOTP.Slot {cell} />{/each}
      </InputOTP.Group>
    {/snippet}
  </InputOTP.Root>
  <div><Toggle data-testid="toggle">a</Toggle></div>
  <ToggleGroup.Root type="single">
    <ToggleGroup.Item value="a" data-testid="toggle-group-item">a</ToggleGroup.Item>
  </ToggleGroup.Root>
  <ToggleGroup.Root type="single" variant="segmented">
    <ToggleGroup.Item value="a" data-testid="toggle-group-item segmented">a</ToggleGroup.Item>
    <ToggleGroup.Item value="b">b</ToggleGroup.Item>
  </ToggleGroup.Root>
  <div data-testid="slider-thumb" data-within="[role=slider]">
    <Slider type="single" value={50} max={100} aria-label="a" />
  </div>
  <div class="h-10" data-testid="resizable-handle" data-within="[data-pane-resizer]">
    <Resizable.PaneGroup direction="horizontal">
      <Resizable.Pane defaultSize={50}>a</Resizable.Pane>
      <Resizable.Handle withHandle />
      <Resizable.Pane defaultSize={50}>b</Resizable.Pane>
    </Resizable.PaneGroup>
  </div>
  <!-- These two show the focus around the control, which is itself not painted. -->
  <div
    class="col-span-2"
    data-testid="range-calendar select"
    data-within="select"
    data-around="span"
  >
    <RangeCalendar captionLayout="dropdown" />
  </div>
  <div data-testid="color-swatch" data-within="input" data-around="span">
    <ColorSwatchInput color="#123456" label="a" onChange={() => {}} />
  </div>
  <div class="overflow-hidden">
    <Tabs.Root value="a">
      <Tabs.List variant="strip">
        <Tabs.Trigger value="a" data-testid="tabs-trigger strip">a</Tabs.Trigger>
        <Tabs.Trigger value="b">b</Tabs.Trigger>
      </Tabs.List>
    </Tabs.Root>
  </div>
  <Tabs.Root value="a">
    <Tabs.List>
      <Tabs.Trigger value="a" data-testid="tabs-trigger">a</Tabs.Trigger>
      <Tabs.Trigger value="b">b</Tabs.Trigger>
    </Tabs.List>
    <Tabs.Content value="a" data-testid="tabs-content">a</Tabs.Content>
  </Tabs.Root>
  <Item.Root href="#a" data-testid="item">a</Item.Root>
  <div class="overflow-hidden">
    <Item.Root href="#a" variant="row" data-testid="item row">a</Item.Root>
  </div>
  <div><Badge href="#a" data-testid="badge">a</Badge></div>
  <div data-testid="badge-remove" data-within="button">
    <Badge onremove={() => {}} removeLabel="a">a</Badge>
  </div>
  <div data-testid="scroll-area" data-within="[data-slot=scroll-area-viewport]">
    <ScrollArea class="h-10"><div class="h-80">a</div></ScrollArea>
  </div>
  <div class="h-10">
    <Command.Root><Command.Input data-testid="command-input" /></Command.Root>
  </div>
  <Sidebar.Provider class="min-h-0">
    <Sidebar.Menu class="gap-5">
      <Sidebar.MenuItem>
        <Sidebar.MenuButton data-testid="sidebar-menu-button">a</Sidebar.MenuButton>
      </Sidebar.MenuItem>
      <Sidebar.MenuItem>
        <Sidebar.MenuButton isActive>b</Sidebar.MenuButton>
        <Sidebar.MenuAction data-testid="sidebar-menu-action">a</Sidebar.MenuAction>
      </Sidebar.MenuItem>
      <Sidebar.MenuItem>
        <Sidebar.MenuSub>
          <Sidebar.MenuSubItem>
            <Sidebar.MenuSubButton href="#a" data-testid="sidebar-menu-sub-button">
              a
            </Sidebar.MenuSubButton>
          </Sidebar.MenuSubItem>
        </Sidebar.MenuSub>
      </Sidebar.MenuItem>
    </Sidebar.Menu>
  </Sidebar.Provider>
</div>
