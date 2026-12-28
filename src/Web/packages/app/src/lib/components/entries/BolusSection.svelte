<script lang="ts">
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import type { Bolus } from "#lib/api/index.js";
  import { BolusType } from "#lib/api/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import Syringe from "@lucide/svelte/icons/syringe";
  import X from "@lucide/svelte/icons/x";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import { isExtended } from "./extended-bolus-parts.svelte.js";

  interface Props {
    bolus: Partial<Bolus>;
    /** Set for a stored bolus: its update request has no type. */
    typeLocked?: boolean;
    /** Set when a save takes the action time that the bolus is stored with. */
    losesActionTime?: boolean;
    onRemove?: () => void;
  }

  let {
    bolus = $bindable(),
    typeLocked = false,
    losesActionTime = false,
    onRemove,
  }: Props = $props();

  let showAdvanced = $state(false);

  const showDuration = $derived(isExtended(bolus.bolusType));

  /** The rate of the extended part; 0 while it is not known. */
  const calculatedRate = $derived.by(() => {
    const atOnce = bolus.bolusType === BolusType.Dual ? bolus.immediateInsulin : 0;
    if (atOnce == null || !bolus.insulin || !bolus.duration || bolus.duration <= 0) {
      return 0;
    }
    return Math.max(0, bolus.insulin - atOnce) / (bolus.duration / 60);
  });

  const bolusTypeLabels: Record<BolusType, string> = {
    [BolusType.Normal]: "Normal",
    [BolusType.Square]: "Square wave",
    [BolusType.Dual]: "Dual wave",
  };
</script>

<div class="space-y-3">
  <div class="flex items-center justify-between">
    <div class="flex items-center gap-2 text-sm font-medium">
      <Syringe class="h-4 w-4 text-entry-bolus" />
      Bolus
    </div>
    {#if onRemove}
      <Button variant="ghost" size="icon-xs" aria-label="Remove insulin" onclick={onRemove}>
        <X class="h-3.5 w-3.5" />
      </Button>
    {/if}
  </div>

  <div class="grid grid-cols-2 gap-3">
    <div class="space-y-1.5">
      <Label for="bolus-insulin">Insulin (U)</Label>
      <Input
        id="bolus-insulin"
        type="number"
        step="0.05"
        min="0"
        bind:value={bolus.insulin}
        placeholder="0.00"
      />
    </div>

    <div class="space-y-1.5">
      <Label for="bolus-type">Bolus type</Label>
      <Select.Root
        type="single"
        disabled={typeLocked}
        value={bolus.bolusType ?? BolusType.Normal}
        onValueChange={(v) => {
          bolus.bolusType = enumValue(BolusType, v) ?? bolus.bolusType;
        }}
      >
        <Select.Trigger
          id="bolus-type"
          aria-describedby={typeLocked ? "bolus-type-locked" : undefined}
        >
          {bolusTypeLabels[bolus.bolusType ?? BolusType.Normal]}
        </Select.Trigger>
        <Select.Content>
          {#each Object.values(BolusType) as bt (bt)}
            <Select.Item value={bt} label={bolusTypeLabels[bt]} />
          {/each}
        </Select.Content>
      </Select.Root>
    </div>
  </div>

  {#if typeLocked}
    <p id="bolus-type-locked" class="text-sm text-muted-foreground">
      Nocturne cannot save a new type for a stored bolus. You cannot change it here.
    </p>
  {/if}

  {#if showDuration}
    <div class="grid grid-cols-2 gap-3">
      {#if bolus.bolusType === BolusType.Dual}
        <div class="space-y-1.5">
          <Label for="bolus-immediate">Given at once (U)</Label>
          <Input
            id="bolus-immediate"
            type="number"
            step="0.05"
            min="0"
            bind:value={bolus.immediateInsulin}
            placeholder="0.00"
          />
        </div>
      {/if}

      <div class="space-y-1.5">
        <Label for="bolus-duration">Duration (min)</Label>
        <Input
          id="bolus-duration"
          type="number"
          step="1"
          min="0"
          bind:value={bolus.duration}
          placeholder="0"
        />
      </div>

      <div class="space-y-1.5">
        <Label for="bolus-rate">Rate (U/hr)</Label>
        <Input
          id="bolus-rate"
          type="text"
          readonly
          disabled
          value={calculatedRate > 0 ? calculatedRate.toFixed(3) : "-"}
        />
      </div>
    </div>
  {/if}

  <Collapsible.Root bind:open={showAdvanced}>
    <Collapsible.Trigger>
      {#snippet child({ props }: { props: Record<string, unknown> })}
        <Button {...props} variant="subtle" size="xs">
          <ChevronDown class="h-3 w-3 transition-transform {showAdvanced ? 'rotate-180' : ''}" />
          Advanced
        </Button>
      {/snippet}
    </Collapsible.Trigger>
    <Collapsible.Content>
      <div class="grid grid-cols-2 gap-3 pt-2">
        <div class="space-y-1.5">
          <Label for="bolus-programmed">Programmed (U)</Label>
          <Input
            id="bolus-programmed"
            type="number"
            step="0.05"
            min="0"
            bind:value={bolus.programmed}
            placeholder="0.00"
          />
        </div>

        <div class="space-y-1.5">
          <Label for="bolus-delivered">Delivered (U)</Label>
          <Input
            id="bolus-delivered"
            type="number"
            step="0.05"
            min="0"
            bind:value={bolus.delivered}
            placeholder="0.00"
          />
        </div>

        <div class="space-y-1.5">
          <Label for="bolus-insulin-type">Insulin type</Label>
          <Input
            id="bolus-insulin-type"
            type="text"
            bind:value={bolus.insulinType}
            aria-describedby={losesActionTime ? "bolus-insulin-type-changed" : undefined}
          />
        </div>

        <div class="space-y-1.5">
          <Label for="bolus-unabsorbed">Unabsorbed (U)</Label>
          <Input
            id="bolus-unabsorbed"
            type="number"
            step="0.05"
            min="0"
            bind:value={bolus.unabsorbed}
            placeholder="0.00"
          />
        </div>
      </div>
      <!-- Always there, so that a screen reader announces the text when it appears. -->
      <p
        id="bolus-insulin-type-changed"
        role="status"
        class="text-sm text-muted-foreground not-empty:pt-2"
      >
        {#if losesActionTime}
          This bolus is stored with the action time of its insulin. When you save another insulin
          type, insulin on board uses the action time in the profile for this bolus.
        {/if}
      </p>
    </Collapsible.Content>
  </Collapsible.Root>
</div>
