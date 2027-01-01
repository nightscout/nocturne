<script lang="ts">
  import * as Command from "#lib/components/ui/command/index.js";
  import * as ContextMenu from "#lib/components/ui/context-menu/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import * as Select from "#lib/components/ui/select/index.js";

  let { kind }: { kind: "dropdown" | "context" | "select" | "command" } = $props();
</script>

<!-- A menu of `kind` with one of each item that the arrow keys reach. -->
<div class="p-5">
  {#if kind === "dropdown"}
    <DropdownMenu.Root>
      <DropdownMenu.Trigger>Open</DropdownMenu.Trigger>
      <DropdownMenu.Content>
        <DropdownMenu.Item>First</DropdownMenu.Item>
        <DropdownMenu.Item>Item</DropdownMenu.Item>
        <DropdownMenu.CheckboxItem>Checkbox</DropdownMenu.CheckboxItem>
        <DropdownMenu.RadioGroup value="">
          <DropdownMenu.RadioItem value="a">Radio</DropdownMenu.RadioItem>
        </DropdownMenu.RadioGroup>
        <DropdownMenu.Sub><DropdownMenu.SubTrigger>Sub</DropdownMenu.SubTrigger></DropdownMenu.Sub>
      </DropdownMenu.Content>
    </DropdownMenu.Root>
  {:else if kind === "context"}
    <ContextMenu.Root>
      <ContextMenu.Trigger>Open</ContextMenu.Trigger>
      <ContextMenu.Content>
        <ContextMenu.Item>First</ContextMenu.Item>
        <ContextMenu.Item>Item</ContextMenu.Item>
        <ContextMenu.CheckboxItem>Checkbox</ContextMenu.CheckboxItem>
        <ContextMenu.RadioGroup value="">
          <ContextMenu.RadioItem value="a">Radio</ContextMenu.RadioItem>
        </ContextMenu.RadioGroup>
        <ContextMenu.Sub><ContextMenu.SubTrigger>Sub</ContextMenu.SubTrigger></ContextMenu.Sub>
      </ContextMenu.Content>
    </ContextMenu.Root>
  {:else if kind === "select"}
    <Select.Root type="single">
      <Select.Trigger>Open</Select.Trigger>
      <Select.Content>
        <Select.Item value="a">First</Select.Item>
        <Select.Item value="b">Item</Select.Item>
      </Select.Content>
    </Select.Root>
  {:else}
    <Command.Root>
      <Command.Input aria-label="Open" />
      <Command.List>
        <Command.Group>
          <Command.Item value="a">First</Command.Item>
          <Command.Item value="b">Item</Command.Item>
          <Command.LinkItem value="c" href="#c">Link</Command.LinkItem>
        </Command.Group>
      </Command.List>
    </Command.Root>
  {/if}
</div>
