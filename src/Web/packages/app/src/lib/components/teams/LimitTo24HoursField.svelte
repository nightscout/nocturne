<script lang="ts">
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";

  interface Props {
    id: string;
    checked: boolean;
    /** Who sees only the last 24 hours, in a sentence. */
    help: string;
    disabled?: boolean;
  }

  let { id, checked = $bindable(false), help, disabled = false }: Props = $props();
</script>

<div class="flex items-start gap-2">
  <Checkbox
    {id}
    {checked}
    onCheckedChange={(next: boolean) => (checked = next === true)}
    aria-describedby={`${id}-help`}
    {disabled}
    class="mt-0.5"
  />
  <div class="flex-1">
    <label for={id} class="cursor-pointer text-sm font-medium select-none"
      >Only the last 24 hours</label
    >
    <p id={`${id}-help`} class="text-xs text-muted-foreground">{help}</p>
  </div>
</div>
