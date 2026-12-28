<script lang="ts">
  /**
   * The exercises and pump connection problems with no recorded end that a rule reads. While one is
   * open, the rule can stay silent, and only an end or a later state corrects it.
   */
  import { toast } from "svelte-sonner";
  import { StateSpanCategory, type OpenStateSpan } from "@nocturne/api-client";
  import {
    getOpenStateSpans,
    updateStateSpan,
  } from "#lib/api/generated/stateSpans.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { permissionGatedMutationError } from "#lib/forms/index.js";
  import { clockInputValue } from "#lib/utils/clock-input.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";
  import { stateSpanCategoryLabel } from "./alert-labels.svelte";
  import type { ReadState } from "./ruleTree";

  interface Props {
    /** The states the rule reads. */
    reads: readonly ReadState[];
  }

  let { reads }: Props = $props();

  const uid = $props.id();
  const MINUTE_MS = 60_000;

  const query = getOpenStateSpans();
  const states = $derived(
    (query.current ?? []).filter((open) =>
      reads.some((r) => r.category === open.category && (!r.state || r.state === open.state))
    )
  );

  /** The state that gets an end, with the browser's local time as the input holds it. */
  let ending = $state<{ id: string; value: string } | null>(null);
  let saving = $state(false);

  function refusal(open: OpenStateSpan, value: string): string | null {
    const end = new Date(value).getTime();
    if (Number.isNaN(end)) return "Enter a date and a time.";
    if (end <= (open.startMills ?? 0)) return "The end must be after the start.";
    if (end > Date.now()) return "The end must not be after the current time.";
    return null;
  }

  function inputTime(mills: number): string {
    return clockInputValue(mills);
  }

  function permissionText(open: OpenStateSpan): string {
    return open.category === StateSpanCategory.PumpConnectivity
      ? "To set an end, you must have the devices.readwrite permission."
      : "To set an end, you must have the treatments.readwrite permission.";
  }

  async function saveEnd(open: OpenStateSpan, value: string) {
    saving = true;
    try {
      await updateStateSpan({
        id: open.id ?? "",
        request: { endMills: new Date(value).getTime() },
      });
      ending = null;
      toast.success("The end is saved.");
    } catch (err) {
      toast.error(permissionGatedMutationError(err, permissionText(open)));
      void query.refresh();
    } finally {
      saving = false;
    }
  }
</script>

{#if query.error && query.current === undefined}
  <div class="mb-4 flex flex-wrap items-center gap-3 rounded-md border p-3 text-sm" role="alert">
    <p>Nocturne could not load the states with no recorded end that this rule uses.</p>
    <Button variant="outline" size="sm" onclick={() => query.refresh()}>Try again</Button>
  </div>
{:else if states.length > 0}
  <section
    class="mb-4 space-y-3 rounded-lg border p-4"
    aria-labelledby="{uid}-title"
    data-testid="open-states"
  >
    <div class="space-y-1">
      <h2 id="{uid}-title" class="font-medium">States with no recorded end</h2>
      <p class="max-w-prose text-sm text-muted-foreground">
        This rule uses these states. Nocturne takes a state with no recorded end as active for 24
        hours after its start.
      </p>
    </div>
    <ul class="divide-y divide-border">
      {#each states as open (open.id)}
        {@const id = open.id ?? ""}
        {@const name = stateSpanCategoryLabel(open.category!)}
        {@const start = formatMediumDateTime(open.startMills)}
        <li class="space-y-3 py-3 first:pt-0 last:pb-0">
          <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
            <div class="min-w-0 text-sm">
              <p class="font-medium tabular-nums">{name} · {start}</p>
              <p class={open.endUnknown ? "text-status-warning" : "text-muted-foreground"}>
                {#if open.endUnknown}
                  Nocturne does not know if this state is still active, so this rule possibly does
                  not work as set.
                {:else}
                  Nocturne takes this state as active.
                {/if}
              </p>
              {#if !open.canEnd}
                <p class="text-muted-foreground">{permissionText(open)}</p>
              {/if}
            </div>
            {#if open.canEnd && ending?.id !== id}
              <Button
                variant="outline"
                size="sm"
                disabled={saving}
                aria-label={`Set an end for ${name}, ${start}`}
                onclick={() => (ending = { id, value: "" })}
              >
                Set an end
              </Button>
            {/if}
          </div>
          {#if open.canEnd && ending?.id === id}
            {@const reason = refusal(open, ending.value)}
            <form
              class="flex flex-wrap items-end gap-3"
              onsubmit={(e) => {
                e.preventDefault();
                if (ending && !reason && !saving) void saveEnd(open, ending.value);
              }}
            >
              <div class="w-full space-y-1.5 sm:w-auto">
                <Label for="{uid}-end">End of the state</Label>
                <Input
                  id="{uid}-end"
                  type="datetime-local"
                  class="w-full sm:w-auto"
                  min={inputTime((open.startMills ?? 0) + MINUTE_MS)}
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
                <Button type="submit" size="sm" disabled={saving || reason != null}>
                  Save end
                </Button>
              </div>
              <p
                id="{uid}-end-help"
                class={[
                  "w-full text-sm",
                  ending.value !== "" && reason ? "text-destructive" : "text-muted-foreground",
                ]}
              >
                {reason ?? "Rules take the state as not active after this time."}
              </p>
            </form>
          {/if}
        </li>
      {/each}
    </ul>
  </section>
{/if}
