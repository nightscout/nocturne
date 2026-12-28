<script lang="ts">
  import {
    InsulinRole,
    type CreateBasalInjectionRequest,
    type PatientInsulin,
  } from "#lib/api/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import Syringe from "@lucide/svelte/icons/syringe";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import { insulinCategoryLabels } from "#lib/components/patient/labels.svelte.js";

  interface Props {
    value: Partial<CreateBasalInjectionRequest>;
    /**
     * The insulins to choose from: those in use on the day of the injection. Undefined until they
     * are read.
     */
    basalInsulins?: PatientInsulin[];
    /** The name of the linked insulin, also when it is not one to choose from. */
    linkedName?: string;
  }

  let { value = $bindable(), basalInsulins, linkedName }: Props = $props();

  let selectedInsulin = $derived(basalInsulins?.find((i) => i.id === value.patientInsulinId));

  let isPremix = $derived(selectedInsulin?.role === InsulinRole.Both);

  let isHighDose = $derived(typeof value.units === "number" && value.units > 100);

  function handleInsulinSelect(next: string) {
    if (next === "") {
      value.patientInsulinId = undefined;
      return;
    }
    const insulin = basalInsulins?.find((i) => i.id === next);
    if (insulin?.id) {
      value.patientInsulinId = insulin.id;
    }
  }
</script>

<div class="space-y-2">
  <Label>
    <Syringe class="h-3.5 w-3.5 text-entry-basal-injection" />
    Basal insulin
  </Label>
  <Select.Root
    type="single"
    value={value.patientInsulinId ?? ""}
    onValueChange={handleInsulinSelect}
  >
    <Select.Trigger>
      {linkedName ?? "Select insulin..."}
    </Select.Trigger>
    <Select.Content>
      {#each basalInsulins ?? [] as insulin (insulin.id)}
        <Select.Item value={insulin.id ?? ""}>
          <div>
            <div>{insulin.name}</div>
            <div class="text-xs text-muted-foreground">
              {(insulin.insulinCategory
                ? insulinCategoryLabels()[insulin.insulinCategory]
                : undefined) ?? insulin.insulinCategory}
            </div>
          </div>
        </Select.Item>
      {/each}
    </Select.Content>
  </Select.Root>
  {#if basalInsulins && linkedName && !selectedInsulin}
    <p class="text-xs text-muted-foreground">
      This insulin is not one of your basal insulins for this day.
    </p>
  {/if}
  {#if isPremix}
    <div class="flex items-start gap-1.5 text-xs text-warning">
      <AlertTriangle class="h-3.5 w-3.5 mt-0.5 shrink-0" />
      <span>This insulin is used for both bolus and basal. Log the basal portion only.</span>
    </div>
  {/if}
</div>

<div class="space-y-2">
  <Label for="basal-units">
    <Syringe class="h-3.5 w-3.5 text-entry-basal-injection" />
    Units (U)
  </Label>
  <Input id="basal-units" type="number" step="0.5" min="0" max="500" bind:value={value.units} />
  {#if isHighDose}
    <div class="flex items-start gap-1.5 text-xs text-warning">
      <AlertTriangle class="h-3.5 w-3.5 mt-0.5 shrink-0" />
      <span>Confirm the dose. This dose is higher than typical.</span>
    </div>
  {/if}
</div>

<div class="space-y-2">
  <Label for="basal-notes">Notes</Label>
  <Textarea id="basal-notes" bind:value={value.notes} placeholder="Optional notes..." rows={3} />
</div>
