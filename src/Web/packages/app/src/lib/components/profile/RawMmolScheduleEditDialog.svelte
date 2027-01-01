<script lang="ts">
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import Target from "@lucide/svelte/icons/target";
  import TrendingUp from "@lucide/svelte/icons/trending-up";
  import ScheduleEditor from "#lib/components/schedule/ScheduleEditor.svelte";
  import { getUnitLabel, type GlucoseUnits } from "#lib/utils/formatting.js";
  import { wrongUnitWarning } from "#lib/utils/wrong-unit.svelte.js";
  import {
    RawMmolScheduleKind,
    TherapyGlucoseField,
    type RawMmolSchedule,
    type TargetEntryInput,
    type TherapyEntryInput,
    type WrongUnitRule,
  } from "@nocturne/api-client";

  interface Props {
    item: RawMmolSchedule;
    /** The units the values are typed in, as they were when the dialog opened */
    units: GlucoseUnits;
    wrongUnitRules?: WrongUnitRule[];
    /** Throws when the dialog must stay open, with what was typed */
    save: (values: {
      sensitivity?: TherapyEntryInput[];
      targetRange?: TargetEntryInput[];
      othersAreRight?: boolean;
    }) => Promise<void>;
    onCloseAutoFocus?: (event: Event) => void;
    open?: boolean;
  }

  let {
    item,
    units,
    wrongUnitRules = [],
    save,
    onCloseAutoFocus,
    open = $bindable(false),
  }: Props = $props();

  let othersAreRight = $state(false);

  const isTarget = $derived(item.kind === RawMmolScheduleKind.TargetRange);
</script>

{#snippet unchangedValues()}
  <Label variant="option">
    <Checkbox bind:checked={othersAreRight} />
    The values that I did not change are right
  </Label>
{/snippet}

<Dialog.Root bind:open>
  <Dialog.Content {onCloseAutoFocus} class="max-h-dvh max-w-full overflow-y-auto sm:max-w-2xl">
    <Dialog.Header>
      <Dialog.Title>Correct the values of {item.displayName}</Dialog.Title>
      <Dialog.Description>
        Nocturne uses the values below, and they can be 18 times too low. Enter the values from your
        pump, your app or your care team.
      </Dialog.Description>
    </Dialog.Header>

    <!-- A grid item is as wide as its widest row unless it may shrink, which cuts the buttons off on a phone. -->
    <div class="min-w-0 max-sm:-mx-3">
      <ScheduleEditor
        title={isTarget ? "Target range" : "Insulin sensitivity (ISF)"}
        description={isTarget ? "Desired blood glucose range" : "BG drop per unit of insulin"}
        unit={isTarget ? getUnitLabel(units) : `${getUnitLabel(units)}/U`}
        icon={isTarget ? Target : TrendingUp}
        iconClass={isTarget ? "text-glucose-in-range-text" : undefined}
        range={isTarget}
        step={units === "mg/dl" ? 1 : 0.1}
        glucose
        inDialog
        entries={(item.entries ?? []).map((e) => ({
          time: e.time,
          low: e.low ?? undefined,
          high: e.high ?? undefined,
          value: e.value ?? undefined,
        }))}
        warning={wrongUnitWarning(
          wrongUnitRules,
          isTarget ? TherapyGlucoseField.Target : TherapyGlucoseField.Sensitivity,
          units
        )}
        save={(typed) =>
          save(
            isTarget
              ? {
                  targetRange: typed.map((e) => ({ time: e.time ?? "", low: e.low, high: e.high })),
                }
              : {
                  sensitivity: typed.map((e) => ({ time: e.time ?? "", value: e.value })),
                  othersAreRight,
                }
          )
        }
        note={isTarget ? undefined : unchangedValues}
        cancel={() => (open = false)}
        saveErrorMessage="We could not save the new values."
      />
    </div>
  </Dialog.Content>
</Dialog.Root>
