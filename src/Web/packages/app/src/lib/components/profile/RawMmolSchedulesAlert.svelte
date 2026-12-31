<script lang="ts">
  import { page } from "$app/state";
  import { alertVariants } from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { toast } from "svelte-sonner";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { bgText, formatLocale, type GlucoseUnits } from "#lib/utils/formatting.js";
  import {
    confirmRawMmolSchedule,
    correctRawMmolSchedule,
    getRawMmolSchedules,
  } from "#lib/api/generated/profiles.generated.remote.js";
  import {
    RawMmolScheduleKind,
    type RawMmolSchedule,
    type RawMmolScheduleEntry,
    type WrongUnitRule,
  } from "@nocturne/api-client";
  import RawMmolScheduleEditDialog from "./RawMmolScheduleEditDialog.svelte";

  let { wrongUnitRules = [] }: { wrongUnitRules?: WrongUnitRule[] } = $props();

  const canWrite = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "therapy.readwrite")
  );
  const schedulesQuery = $derived(canWrite ? getRawMmolSchedules() : null);
  const schedules = $derived(schedulesQuery?.current ?? []);

  let editing = $state.raw<{ item: RawMmolSchedule; units: GlucoseUnits } | null>(null);
  let editOpen = $state(false);
  let confirming = $state<string | null>(null);
  let refusal = $state<string | null>(null);
  let notice = $state<HTMLElement | null>(null);

  function kindName(item: RawMmolSchedule): string {
    return item.kind === RawMmolScheduleKind.TargetRange
      ? "Target range"
      : "Insulin sensitivity (ISF)";
  }

  function numbers(entry: RawMmolScheduleEntry): number[] {
    return [entry.low, entry.high, entry.value].filter((value) => value != null);
  }

  function text(entry: RawMmolScheduleEntry, format: (value: number) => string): string {
    const [first, last = first] = numbers(entry);
    return first === last ? format(first) : `${format(first)} to ${format(last)}`;
  }

  // As stored: rounded to a whole mg/dL, 6.1 would hide what looks wrong.
  const stored = (value: number) =>
    value.toLocaleString(formatLocale(), { maximumFractionDigits: 2 });

  function edit(item: RawMmolSchedule) {
    refusal = null;
    editing = { item, units: glucoseUnits.current };
    editOpen = true;
  }

  /** Sends an answer. The buttons of the answered line go away, so the focus moves to the notice. */
  async function answer(send: () => Promise<unknown>, saved: string) {
    refusal = null;
    try {
      await send();
    } catch (err) {
      if (errorStatus(err) !== 409) throw err;
      await schedulesQuery?.refresh().catch(() => {});
      refusal = describeSubmitError(err, "We could not save your answer.");
      return;
    }
    toast.success(saved);
    notice?.focus();
  }

  async function confirm(item: RawMmolSchedule) {
    const { id, revision } = item;
    if (!id || !revision) return;
    confirming = id;
    try {
      await answer(
        () => confirmRawMmolSchedule({ id, request: { revision } }),
        "Your answer is saved."
      );
    } catch (err) {
      refusal = describeSubmitError(err, "We could not save your answer.");
    } finally {
      confirming = null;
    }
  }

  async function correct(
    values: Pick<Parameters<typeof correctRawMmolSchedule>[0]["request"], "sensitivity" | "targetRange">
  ) {
    const { id, revision } = editing?.item ?? {};
    if (!editing || !id || !revision) return;
    const request = { revision, glucoseUnits: editing.units, ...values };
    await answer(() => correctRawMmolSchedule({ id, request }), "The new values are saved.");
    editOpen = false;
  }
</script>

{#if canWrite}
  <div bind:this={notice} tabindex="-1" class="outline-none empty:hidden">
    {#if schedules.length > 0}
      <section aria-labelledby="raw-mmol-title" class={alertVariants({ variant: "warning" })}>
        <TriangleAlert class="h-4 w-4" aria-hidden="true" />
        <div class="col-start-2 space-y-3 text-sm">
          <div>
            <h2 id="raw-mmol-title" class="font-medium">Check these profile values</h2>
            <p>
              They look like mmol/L, but Nocturne uses them as mg/dL. If they are wrong, insulin and
              alert calculations are wrong too.
            </p>
          </div>
          {#each schedules as item (item.id)}
            {@const labelId = `raw-mmol-${item.id}`}
            <div class="space-y-1">
              <h3 id={labelId} class="font-medium">{item.displayName}: {kindName(item)}</h3>
              <ul class="flex flex-wrap gap-x-4 gap-y-1 tabular-nums">
                {#each item.entries ?? [] as entry (entry.time)}
                  <li>
                    {entry.time}
                    <span class="font-medium">{text(entry, stored)} mg/dL</span>
                    {#if glucoseUnits.current === "mmol"}
                      ({text(entry, (value) => bgText(value))} mmol/L)
                    {/if}
                  </li>
                {/each}
              </ul>
              <div class="flex flex-wrap gap-2 pt-1">
                <Button
                  variant="outline"
                  size="sm"
                  aria-describedby={labelId}
                  disabled={confirming !== null}
                  onclick={() => edit(item)}
                >
                  Correct the values
                </Button>
                <Button
                  variant="ghost"
                  size="sm"
                  aria-describedby={labelId}
                  disabled={confirming !== null}
                  onclick={() => confirm(item)}
                >
                  {confirming === item.id ? "Saving..." : "These values are right"}
                </Button>
              </div>
            </div>
          {/each}
        </div>
      </section>
    {/if}
    {#if refusal}
      <p role="alert" class="mt-2 text-sm text-destructive">{refusal}</p>
    {/if}
  </div>

  {#if editing}
    <RawMmolScheduleEditDialog
      item={editing.item}
      units={editing.units}
      {wrongUnitRules}
      save={correct}
      bind:open={editOpen}
    />
  {/if}
{/if}
