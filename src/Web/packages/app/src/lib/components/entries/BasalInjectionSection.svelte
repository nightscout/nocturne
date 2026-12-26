<script lang="ts">
  import { labelFor } from "#lib/components/ui/enum-value.js";
  import { InsulinRole, type BasalInjection, type PatientInsulin } from "#lib/api/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Syringe from "@lucide/svelte/icons/syringe";
  import X from "@lucide/svelte/icons/x";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import * as patientRemote from "#lib/api/generated/patientRecords.generated.remote.js";
  import { insulinCategoryLabels } from "#lib/components/patient/labels.svelte.js";
  import { basalInsulinsInUse } from "#lib/components/patient/insulins-in-use.js";

  interface Props {
    injection: Partial<BasalInjection>;
    /** The time of the injection, which decides the insulins to choose from. */
    mills: number;
    /** The offset the injection is sent with, which places its day as the API does. */
    utcOffset: number | undefined;
    onRemove?: () => void;
  }

  let { injection = $bindable(), mills, utcOffset, onRemove }: Props = $props();

  // Long-acting injections reference a configured PatientInsulin (Basal/Both
  // role). The hidden form submits insulinContext.patientInsulinId; the server
  // resolves the full TreatmentInsulinContext snapshot at write time.
  const insulinsResource = patientRemote.getInsulins();
  let patientInsulins: PatientInsulin[] = $derived(insulinsResource.current ?? []);

  let eligibleInsulins = $derived(basalInsulinsInUse(patientInsulins, mills, utcOffset));

  let selectedId = $derived(injection.insulinContext?.patientInsulinId);
  let selectedInsulin = $derived(eligibleInsulins.find((i) => i.id === selectedId));
  let linkedName = $derived(
    selectedId
      ? (patientInsulins.find((i) => i.id === selectedId)?.name ??
          injection.insulinContext?.insulinName)
      : undefined
  );
  let isPremix = $derived(selectedInsulin?.role === InsulinRole.Both);
  let isHighDose = $derived(typeof injection.units === "number" && injection.units > 100);

  function handleInsulinSelect(next: string) {
    const insulin = eligibleInsulins.find((i) => i.id === next);
    if (!insulin?.id) {
      injection.insulinContext = undefined;
      return;
    }
    injection.insulinContext = {
      patientInsulinId: insulin.id,
      insulinName: insulin.name,
      dia: insulin.dia,
      peak: insulin.peak,
      curve: insulin.curve,
      concentration: insulin.concentration,
    };
  }
</script>

<div class="space-y-3">
  <div class="flex items-center justify-between">
    <div class="flex items-center gap-2 text-sm font-medium">
      <Syringe class="h-4 w-4 text-entry-basal-injection" />
      Long-acting injection
    </div>
    {#if onRemove}
      <Button
        variant="ghost"
        size="icon-xs"
        aria-label="Remove long-acting injection"
        onclick={onRemove}
      >
        <X class="h-3.5 w-3.5" />
      </Button>
    {/if}
  </div>

  <div class="space-y-1.5">
    <Label>Basal insulin</Label>
    <Select.Root type="single" value={selectedId ?? ""} onValueChange={handleInsulinSelect}>
      <Select.Trigger>
        {linkedName ?? "Select insulin..."}
      </Select.Trigger>
      <Select.Content>
        {#each eligibleInsulins as insulin (insulin.id)}
          <Select.Item value={insulin.id ?? ""}>
            <div>
              <div>{insulin.name}</div>
              <div class="text-xs text-muted-foreground">
                {labelFor(insulinCategoryLabels(), insulin.insulinCategory) ??
                  insulin.insulinCategory}
              </div>
            </div>
          </Select.Item>
        {/each}
      </Select.Content>
    </Select.Root>
    {#if insulinsResource.current && linkedName && !selectedInsulin}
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

  <div class="space-y-1.5">
    <Label for="basal-section-units">Units (U)</Label>
    <Input
      id="basal-section-units"
      type="number"
      step="0.5"
      min="0"
      max="500"
      bind:value={injection.units}
    />
    {#if isHighDose}
      <div class="flex items-start gap-1.5 text-xs text-warning">
        <AlertTriangle class="h-3.5 w-3.5 mt-0.5 shrink-0" />
        <span>Confirm the dose. This dose is higher than typical.</span>
      </div>
    {/if}
  </div>

  <div class="space-y-1.5">
    <Label for="basal-section-notes">Notes</Label>
    <Textarea
      id="basal-section-notes"
      bind:value={injection.notes}
      placeholder="Optional notes..."
      rows={2}
    />
  </div>
</div>
