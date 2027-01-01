<script lang="ts">
  import type { Icon } from "@lucide/svelte";
  import type { Snippet } from "svelte";
  import { Card, CardContent } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import ScheduleView from "./ScheduleView.svelte";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { convertToDisplayUnits, timeStringToSeconds } from "#lib/utils/formatting.js";

  interface Entry {
    time?: string;
    timeAsSeconds?: number;
    low?: number;
    high?: number;
    value?: number;
  }

  interface Props {
    title: string;
    description: string;
    unit: string;
    icon: typeof Icon;
    iconClass?: string;
    /** Low/high entries (target range) rather than one value per entry */
    range?: boolean;
    /** The stored entries; glucose values are in mg/dL */
    entries: Entry[];
    /** The values are glucose values, shown and typed in the person's display units */
    glucose?: boolean;
    step: number;
    /** Whether a value may be zero, as a basal rate can */
    allowZero?: boolean;
    /** A note under a value that looks wrong */
    warning?: (value: number) => string | undefined;
    /** Shown above the buttons */
    note?: Snippet;
    /** In a dialog, which is a frame of its own and narrow on a phone, no card is drawn */
    inDialog?: boolean;
    /** Called with the entries as typed: in display units when `glucose` is set */
    save: (entries: Entry[]) => Promise<void>;
    cancel: () => void;
    saveErrorMessage: string;
  }

  let {
    title,
    description,
    unit,
    icon,
    iconClass,
    range = false,
    entries,
    glucose = false,
    step,
    allowZero = false,
    warning,
    note,
    inDialog = false,
    save,
    cancel,
    saveErrorMessage,
  }: Props = $props();

  // mg/dL is shown as stored: rounding it here would change a value that nobody edited.
  const toDisplay = (value: number | undefined) =>
    value !== undefined && glucose && glucoseUnits.current === "mmol"
      ? convertToDisplayUnits(value, "mmol")
      : value;

  function initialDraft(): Entry[] {
    if (entries.length === 0) return [{ time: "00:00" }];
    return entries.map((e) =>
      range
        ? { time: e.time ?? "00:00", low: toDisplay(e.low), high: toDisplay(e.high) }
        : { time: e.time ?? "00:00", value: toDisplay(e.value) }
    );
  }

  let draft = $state<Entry[]>(initialDraft());
  let saving = $state(false);
  let saveError = $state<string | null>(null);

  const validationError = $derived.by(() => {
    if (draft.some((e) => !e.time)) return "Every time block needs a start time.";
    if (!draft.some((e) => timeStringToSeconds(e.time) === 0))
      return "One time block must start at 00:00.";
    if (range) {
      if (draft.some((e) => !((e.low ?? 0) > 0 && (e.high ?? 0) > 0)))
        return "Low and high targets must be greater than zero.";
      if (draft.some((e) => (e.low ?? 0) > (e.high ?? 0)))
        return "Each low target must not be above its high target.";
    } else if (allowZero) {
      if (draft.some((e) => !((e.value ?? -1) >= 0))) return "Each value must be zero or more.";
    } else if (draft.some((e) => !((e.value ?? 0) > 0))) {
      return "Each value must be greater than zero.";
    }
    if (new Set(draft.map((e) => e.time)).size !== draft.length)
      return "Time blocks must have unique start times.";
    return null;
  });

  async function submit() {
    if (validationError) return;
    saving = true;
    saveError = null;
    try {
      await save(draft.map((e) => ({ ...e, timeAsSeconds: timeStringToSeconds(e.time) })));
    } catch (err) {
      saveError = describeSubmitError(err, saveErrorMessage);
    } finally {
      saving = false;
    }
  }
</script>

{#snippet editor()}
  <ScheduleView
    {title}
    {description}
    {unit}
    {icon}
    {iconClass}
    entries={draft}
    onchange={(next) => (draft = next)}
    {range}
    {step}
    min={allowZero ? 0 : step}
    {warning}
  />
  {#if validationError}
    <p class="text-sm text-destructive">{validationError}</p>
  {/if}
  {@render note?.()}
  {#if saveError}
    <p class="text-sm text-destructive">{saveError}</p>
  {/if}
  <div class="flex justify-end gap-2">
    <Button variant="outline" disabled={saving} onclick={cancel}>Cancel</Button>
    <Button disabled={saving || !!validationError} onclick={submit}>
      {saving ? "Saving..." : "Save"}
    </Button>
  </div>
{/snippet}

{#if inDialog}
  <div class="space-y-4">{@render editor()}</div>
{:else}
  <Card>
    <CardContent class="space-y-4 pt-6">{@render editor()}</CardContent>
  </Card>
{/if}
