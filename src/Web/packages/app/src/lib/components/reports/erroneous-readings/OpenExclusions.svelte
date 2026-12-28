<script lang="ts">
  /**
   * Every period that statistics leave out and that has no end, whatever the report range. A caller
   * with glucose write gives one an end or removes it here.
   */
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { toast } from "svelte-sonner";
  import {
    deleteOpenExclusion,
    endOpenExclusion,
  } from "#lib/api/generated/erroneousReadings.generated.remote.js";
  import { DataExclusionState, type OpenDataExclusion } from "#lib/api/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { clockInputMills, clockInputValue } from "#lib/utils/clock-input.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";
  import { exclusionWriteError, isBeforeLastDay, offerUndo } from "./exclusion-writes.svelte";

  interface Props {
    exclusions: OpenDataExclusion[];
    /** True when the caller has glucose write, which a change needs. */
    canChange: boolean;
    /** True when the caller can see the last 24 hours only, so an end must be in them. */
    limitedToLastDay?: boolean;
    /** Called after a period gets an end, is removed or is restored. */
    onChanged: () => void;
  }

  let { exclusions, canChange, limitedToLastDay = false, onChanged }: Props = $props();

  const zone = getRecordZone();

  const uid = $props.id();
  const MINUTE_MS = 60_000;

  /** The period that gets an end, as the input holds it. */
  let ending = $state<{ id: string; value: string } | null>(null);
  let saving = $state(false);

  function kind(exclusion: OpenDataExclusion): string {
    switch (exclusion.state) {
      case DataExclusionState.UserMarked:
        return "Marked as not accurate";
      case DataExclusionState.SensorError:
        return "Sensor error";
      case DataExclusionState.CompressionLow:
        return "Compression low";
      default:
        return "Reason not known";
    }
  }

  function refusal(exclusion: OpenDataExclusion, value: string): string | null {
    const end = clockInputMills(value, zone.current);
    if (Number.isNaN(end)) return "Enter a date and a time.";
    if (end <= (exclusion.startMills ?? 0)) return "The end must be after the start.";
    if (end > Date.now()) return "The end must not be after the current time.";
    if (limitedToLastDay && isBeforeLastDay(end))
      return "You can see the last 24 hours only. The end must be in the last 24 hours.";
    return null;
  }

  function inputTime(mills: number): string {
    return clockInputValue(mills, zone.current);
  }

  async function saveEnd(id: string, value: string) {
    saving = true;
    try {
      await endOpenExclusion({ id, request: { endMills: clockInputMills(value, zone.current) } });
      ending = null;
      toast.success("The period has an end now.");
      onChanged();
    } catch (err) {
      refused(err);
    } finally {
      saving = false;
    }
  }

  /** Reads the list again too: a refused period can have an end, or be gone, since it was read. */
  function refused(err: unknown) {
    toast.error(exclusionWriteError(err));
    onChanged();
  }

  async function remove(id: string) {
    saving = true;
    try {
      await deleteOpenExclusion(id);
      if (ending?.id === id) ending = null;
      onChanged();
      offerUndo("The period is removed.", id, onChanged);
    } catch (err) {
      refused(err);
    } finally {
      saving = false;
    }
  }
</script>

{#if exclusions.length > 0}
  <section class="space-y-3 rounded-lg border p-4" aria-labelledby="{uid}-title">
    <div class="space-y-1">
      <h2 id="{uid}-title" class="font-semibold">Periods with no end</h2>
      <p class="max-w-prose text-sm text-muted-foreground">
        Statistics do not use the glucose readings after the start of these periods. This list does
        not use the report dates.
        {#if !canChange}
          To change a period, you must have the glucose.readwrite permission.
        {/if}
      </p>
    </div>
    <ul class="divide-y divide-border">
      {#each exclusions as exclusion (exclusion.id)}
        {@const id = exclusion.id ?? ""}
        {@const start = formatMediumDateTime(exclusion.startMills, zone.current)}
        <li class="space-y-3 py-3 first:pt-0 last:pb-0">
          <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
            <div class="min-w-0">
              <p class="font-medium tabular-nums">{start} · No end</p>
              <p class="text-sm text-muted-foreground">{kind(exclusion)}</p>
              {#if exclusion.copiedFromRemote}
                <p class="max-w-prose text-sm text-muted-foreground">
                  This period is a copy from another Nocturne site. A change here does not change
                  that site. If that site gives the period an end, a sync can write that end here.
                </p>
              {/if}
            </div>
            {#if canChange && ending?.id !== id}
              <div class="flex gap-2 print:hidden">
                <Button
                  variant="outline"
                  size="sm"
                  disabled={saving}
                  aria-label={`Set an end for the period that started ${start}`}
                  onclick={() => (ending = { id, value: "" })}
                >
                  Set an end
                </Button>
                <Button
                  variant="outline"
                  size="sm"
                  disabled={saving}
                  aria-label={`Remove the period that started ${start}`}
                  onclick={() => remove(id)}
                >
                  Remove
                </Button>
              </div>
            {/if}
          </div>
          {#if canChange && ending?.id === id}
            {@const reason = refusal(exclusion, ending.value)}
            <form
              class="flex flex-wrap items-end gap-3 print:hidden"
              onsubmit={(e) => {
                e.preventDefault();
                if (ending && !reason) saveEnd(id, ending.value);
              }}
            >
              <div class="w-full space-y-1.5 sm:w-auto">
                <Label for="{uid}-end">End of the period</Label>
                <Input
                  id="{uid}-end"
                  type="datetime-local"
                  class="w-full sm:w-auto"
                  min={inputTime((exclusion.startMills ?? 0) + MINUTE_MS)}
                  max={inputTime(Date.now())}
                  aria-describedby="{uid}-end-help"
                  aria-invalid={ending.value !== "" && reason != null}
                  bind:value={ending.value}
                />
              </div>
              <div class="flex gap-2">
                <Button
                  type="button"
                  variant="outline"
                  size="sm"
                  disabled={saving}
                  onclick={() => (ending = null)}
                >
                  Cancel
                </Button>
                <Button type="submit" size="sm" disabled={saving || reason != null}>Save</Button>
              </div>
              <p
                id="{uid}-end-help"
                class={[
                  "w-full text-sm",
                  ending.value !== "" && reason ? "text-destructive" : "text-muted-foreground",
                ]}
              >
                {reason ?? "Statistics use the readings after this time again."}
              </p>
            </form>
          {/if}
        </li>
      {/each}
    </ul>
  </section>
{/if}
