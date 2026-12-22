<script lang="ts">
  import { FormField } from "#lib/forms/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { endsBeforeStart } from "./usage-dates";

  interface Props {
    idPrefix: string;
    startName: string;
    endName: string;
    startDate: string;
    endDate: string;
  }

  let {
    idPrefix,
    startName,
    endName,
    startDate = $bindable(),
    endDate = $bindable(),
  }: Props = $props();
</script>

<div class="grid gap-4 @sm:grid-cols-2">
  <FormField label="Start date" id="{idPrefix}-start">
    {#snippet control(field)}
      <Input {...field} name={startName} type="date" bind:value={startDate} />
    {/snippet}
  </FormField>
  <FormField
    label="End date"
    id="{idPrefix}-end"
    issues={endsBeforeStart(startDate, endDate)
      ? "The end date is before the start date."
      : undefined}
  >
    {#snippet control(field)}
      <Input {...field} name={endName} type="date" bind:value={endDate} />
    {/snippet}
  </FormField>
</div>
