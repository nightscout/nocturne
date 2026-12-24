<script lang="ts">
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import { GlucoseType, GlucoseUnit } from "#lib/api/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import Droplet from "@lucide/svelte/icons/droplet";

  interface Props {
    form: {
      glucose: number | null | undefined;
      glucoseType: GlucoseType | undefined;
      units: GlucoseUnit | undefined;
    };
  }

  let { form = $bindable() }: Props = $props();

  /** A stored check without a unit is in mg/dL, as the API reads it. */
  const units = $derived(form.units ?? GlucoseUnit.MgDl);

  const glucoseTypeOptions: GlucoseType[] = [GlucoseType.Finger, GlucoseType.Sensor];
</script>

<div class="space-y-2">
  <Label for="glucose">
    <Droplet class="h-3.5 w-3.5 text-entry-bg-check" />
    Glucose
  </Label>
  <Input
    id="glucose"
    type="number"
    step={units === GlucoseUnit.Mmol ? "0.1" : "1"}
    min="0"
    bind:value={form.glucose}
  />
</div>

<div class="grid grid-cols-2 gap-4">
  <div class="space-y-2">
    <Label>Glucose type</Label>
    <Select.Root
      type="single"
      value={form.glucoseType ?? ""}
      onValueChange={(v) => {
        form.glucoseType = enumValue(GlucoseType, v);
      }}
    >
      <Select.Trigger>
        {form.glucoseType || "Select..."}
      </Select.Trigger>
      <Select.Content>
        {#each glucoseTypeOptions as opt (opt)}
          <Select.Item value={opt}>{opt}</Select.Item>
        {/each}
      </Select.Content>
    </Select.Root>
  </div>
  <div class="space-y-2">
    <Label>Units</Label>
    <Select.Root
      type="single"
      value={units}
      onValueChange={(v) => {
        form.units = enumValue(GlucoseUnit, v) ?? form.units;
      }}
    >
      <Select.Trigger>
        {units === GlucoseUnit.Mmol ? "mmol/L" : "mg/dL"}
      </Select.Trigger>
      <Select.Content>
        <Select.Item value={GlucoseUnit.MgDl}>mg/dL</Select.Item>
        <Select.Item value={GlucoseUnit.Mmol}>mmol/L</Select.Item>
      </Select.Content>
    </Select.Root>
  </div>
</div>
