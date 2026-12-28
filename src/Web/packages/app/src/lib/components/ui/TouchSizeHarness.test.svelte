<script lang="ts">
  import { Button, type ButtonSize } from "#lib/components/ui/button/index.js";
  import * as Command from "#lib/components/ui/command/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import * as InputGroup from "#lib/components/ui/input-group/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Toggle } from "#lib/components/ui/toggle/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";

  const buttons: ButtonSize[] = [
    "default",
    "sm",
    "lg",
    "cta",
    "icon",
    "icon-sm",
    "xs",
    "icon-xs",
    "icon-2xs",
  ];
</script>

{#each buttons as size (size)}
  <Button {size} data-testid="button {size}">x</Button>
{/each}
{#each ["default", "sm", "heading", "page-title", "xs"] as const as size (size)}
  <Input {size} data-testid="input {size}" />
{/each}
<Input variant="inline" data-testid="input inline" />
{#each ["default", "sm", "xs"] as const as size (size)}
  <Select.Root type="single">
    <Select.Trigger {size} data-testid="select {size}">x</Select.Trigger>
  </Select.Root>
{/each}
{#each ["default", "sm", "lg", "xs", "icon-xs"] as const as size (size)}
  <Toggle {size} data-testid="toggle {size}">x</Toggle>
{/each}
<ToggleGroup.Root type="single" size="sm">
  <ToggleGroup.Item value="a" data-testid="toggle-group-item sm">x</ToggleGroup.Item>
</ToggleGroup.Root>
<ToggleGroup.Root
  type="single"
  variant="segmented"
  class="w-full flex-wrap"
  data-testid="group segmented"
>
  {#each ["All", "Typical day", "Around an event", "Compare periods"] as label (label)}
    <ToggleGroup.Item value={label}>{label}</ToggleGroup.Item>
  {/each}
</ToggleGroup.Root>
<ToggleGroup.Root type="single" variant="outline" class="w-[280px]" data-testid="group joined">
  {#each ["M", "T", "W", "Th", "F", "Sa", "Su"] as day (day)}
    <ToggleGroup.Item value={day}>{day}</ToggleGroup.Item>
  {/each}
</ToggleGroup.Root>
<ToggleGroup.Root type="single" variant="segmented" size="sm" data-testid="group fit">
  <ToggleGroup.Item value="a">All</ToggleGroup.Item>
  <ToggleGroup.Item value="b">Needs attention</ToggleGroup.Item>
</ToggleGroup.Root>
<InputGroup.Root data-testid="input-group">
  <InputGroup.Input />
</InputGroup.Root>
<Command.Root>
  <Command.Input data-testid="command-input" />
</Command.Root>
