<script lang="ts">
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import { BolusType, InsulinRole, type PatientInsulin } from "#lib/api/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import Syringe from "@lucide/svelte/icons/syringe";
  import { insulinCategoryLabels } from "#lib/components/patient/labels.svelte.js";

  interface Props {
    form: {
      insulin: number | null | undefined;
      bolusType: BolusType | undefined;
      programmed: number | undefined;
      delivered: number | undefined;
      duration: number | undefined;
      immediateInsulin: number | undefined;
      automatic: boolean;
      insulinType: string;
      patientInsulinId: string | undefined;
    };
    patientInsulins?: PatientInsulin[];
    /** The insulin the bolus is stored with, which it keeps also when that is used only as basal. */
    storedInsulinId?: string;
    /** Set for a stored bolus: its update request has no type. */
    typeLocked?: boolean;
    onAddInsulin?: () => void;
  }

  let {
    form = $bindable(),
    patientInsulins = [],
    storedInsulinId,
    typeLocked = false,
    onAddInsulin,
  }: Props = $props();

  const bolusTypeOptions: BolusType[] = [BolusType.Normal, BolusType.Square, BolusType.Dual];

  const currentInsulins = $derived((patientInsulins ?? []).filter((i) => i.isCurrent));
  const isBasalOnly = (insulin: PatientInsulin) => insulin.role === InsulinRole.Basal;
  const hasBasalOnly = $derived(currentInsulins.some(isBasalOnly));

  const roleOrder: Record<string, number> = { Bolus: 0, Both: 1, Basal: 2 };
  let sortedInsulins = $derived(
    currentInsulins
      .filter((i) => !isBasalOnly(i) || i.id === storedInsulinId)
      .sort((a, b) => (roleOrder[a.role ?? ""] ?? 3) - (roleOrder[b.role ?? ""] ?? 3))
  );

  function handleInsulinSelect(value: string) {
    if (value === "__add_new__") {
      onAddInsulin?.();
      return;
    }
    if (value === "") {
      form.patientInsulinId = undefined;
      form.insulinType = "";
      return;
    }
    const insulin = sortedInsulins.find((i) => i.id === value);
    if (insulin) {
      form.patientInsulinId = insulin.id;
      form.insulinType = insulin.name ?? "";
    }
  }
</script>

<div class="grid grid-cols-2 gap-4">
  <div class="space-y-2">
    <Label for="insulin">
      <Syringe class="h-3.5 w-3.5 text-entry-bolus" />
      Insulin (U)
    </Label>
    <Input id="insulin" type="number" step="0.05" min="0" bind:value={form.insulin} />
  </div>
  <div class="space-y-2">
    <Label for="bolus-type">Bolus type</Label>
    <Select.Root
      type="single"
      disabled={typeLocked}
      value={form.bolusType ?? ""}
      onValueChange={(v) => {
        form.bolusType = enumValue(BolusType, v);
      }}
    >
      <Select.Trigger
        id="bolus-type"
        aria-describedby={typeLocked ? "bolus-type-locked" : undefined}
      >
        {form.bolusType || "Select..."}
      </Select.Trigger>
      <Select.Content>
        {#each bolusTypeOptions as opt (opt)}
          <Select.Item value={opt}>{opt}</Select.Item>
        {/each}
      </Select.Content>
    </Select.Root>
  </div>
</div>

{#if form.bolusType === BolusType.Dual}
  <div class="space-y-2">
    <Label for="immediate-insulin">Given at once (U)</Label>
    <Input
      id="immediate-insulin"
      type="number"
      step="0.05"
      min="0"
      bind:value={form.immediateInsulin}
    />
  </div>
{/if}

{#if typeLocked}
  <p id="bolus-type-locked" class="text-sm text-muted-foreground">
    Nocturne cannot save a new type for a stored bolus. You cannot change it here.
  </p>
{/if}

<div class="grid grid-cols-3 gap-4">
  <div class="space-y-2">
    <Label for="programmed">Programmed</Label>
    <Input
      id="programmed"
      type="number"
      step="0.05"
      min="0"
      bind:value={form.programmed}
      placeholder="\u2014"
    />
  </div>
  <div class="space-y-2">
    <Label for="delivered">Delivered</Label>
    <Input
      id="delivered"
      type="number"
      step="0.05"
      min="0"
      bind:value={form.delivered}
      placeholder="\u2014"
    />
  </div>
  <div class="space-y-2">
    <Label for="duration">Duration (min)</Label>
    <Input
      id="duration"
      type="number"
      step="1"
      min="0"
      bind:value={form.duration}
      placeholder="\u2014"
    />
  </div>
</div>

<div class="space-y-2">
  <Label>Insulin</Label>
  {#if form.insulinType && !form.patientInsulinId}
    <div class="mb-1.5">
      <Badge variant="secondary">{form.insulinType} (unlinked)</Badge>
    </div>
  {/if}
  <Select.Root
    type="single"
    value={form.patientInsulinId ?? ""}
    onValueChange={handleInsulinSelect}
  >
    <Select.Trigger>
      {#if form.patientInsulinId}
        {sortedInsulins.find((i) => i.id === form.patientInsulinId)?.name ?? "Select insulin..."}
      {:else}
        Select insulin...
      {/if}
    </Select.Trigger>
    <Select.Content>
      {#each sortedInsulins as insulin (insulin.id)}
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
      {#if sortedInsulins.length > 0}
        <div class="h-px bg-border my-1"></div>
      {/if}
      <Select.Item value="__add_new__">
        <div class="text-primary">Add new insulin...</div>
      </Select.Item>
    </Select.Content>
  </Select.Root>
  {#if hasBasalOnly}
    <p class="text-sm text-muted-foreground">
      Record a dose of basal insulin as a "Long-acting injection", not as a bolus.
    </p>
  {/if}
</div>

<div class="flex items-center gap-2">
  <Checkbox id="automatic" bind:checked={form.automatic} />
  <Label for="automatic" variant="option" class="cursor-pointer">Automatic</Label>
</div>
