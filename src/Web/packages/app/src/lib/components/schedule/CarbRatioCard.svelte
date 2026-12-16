<script lang="ts">
  import { EmptyState } from "#lib/components/shared/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Droplet from "@lucide/svelte/icons/droplet";
  import Pencil from "@lucide/svelte/icons/pencil";
  import ScheduleView from "./ScheduleView.svelte";
  import { createCarbRatioSchedule } from "#lib/api/generated/profiles.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { timeStringToSeconds } from "#lib/utils/formatting.js";
  import type { CarbRatioSchedule } from "@nocturne/api-client";

  interface Props {
    profileName: string;
    schedule: CarbRatioSchedule | null;
    readOnly?: boolean;
  }

  interface DraftEntry {
    time?: string;
    value?: number;
  }

  let { profileName, schedule, readOnly = false }: Props = $props();

  let editing = $state(false);
  let saving = $state(false);
  let saveError = $state<string | null>(null);
  let draft = $state<DraftEntry[]>([]);

  // Switching profiles must not carry the previous profile's draft into the new one.
  $effect(() => {
    if (!profileName) return;
    editing = false;
    saveError = null;
    draft = [];
  });

  function startEdit() {
    if (schedule?.entries?.length) {
      draft = schedule.entries.map((e) => ({
        time: e.time ?? "00:00",
        value: e.value,
      }));
    } else {
      draft = [{ time: "00:00" }];
    }
    saveError = null;
    editing = true;
  }

  const validationError = $derived.by(() => {
    if (draft.some((e) => !e.time)) return "Every time block needs a start time.";
    const isPositive = (value: number | undefined) =>
      typeof value === "number" && Number.isFinite(value) && value > 0;
    if (draft.some((e) => !isPositive(e.value))) return "Carb ratios must be greater than zero.";
    if (new Set(draft.map((e) => e.time)).size !== draft.length)
      return "Time blocks must have unique start times.";
    return null;
  });

  async function save() {
    if (validationError) return;
    saving = true;
    saveError = null;
    try {
      await createCarbRatioSchedule({
        profileName,
        timestamp: new Date().toISOString(),
        dataSource: "manual",
        entries: draft.map((e) => ({
          time: e.time,
          timeAsSeconds: timeStringToSeconds(e.time),
          value: e.value,
        })),
      });
      editing = false;
    } catch (err) {
      saveError = describeSubmitError(err, "Failed to save carb ratios");
    } finally {
      saving = false;
    }
  }
</script>

{#if editing}
  <Card>
    <CardContent class="space-y-4 pt-6">
      <ScheduleView
        title="Carb ratios (I:C)"
        description="Grams of carbs per unit of insulin"
        unit="g/U"
        icon={Droplet}
        iconClass="text-success"
        entries={draft}
        onchange={(entries) => (draft = entries)}
        step={0.1}
        min={0}
      />
      {#if validationError}
        <p class="text-sm text-destructive">{validationError}</p>
      {/if}
      {#if saveError}
        <p class="text-sm text-destructive">{saveError}</p>
      {/if}
      <div class="flex justify-end gap-2">
        <Button variant="outline" disabled={saving} onclick={() => (editing = false)}>
          Cancel
        </Button>
        <Button disabled={saving || !!validationError} onclick={save}>
          {saving ? "Saving..." : "Save"}
        </Button>
      </div>
    </CardContent>
  </Card>
{:else if schedule?.entries?.length}
  <ScheduleView
    title="Carb ratios (I:C)"
    description="Grams of carbs per unit of insulin"
    unit="g/U"
    icon={Droplet}
    iconClass="text-success"
    entries={schedule.entries}
  >
    {#snippet actions()}
      {#if !readOnly}
        <Button variant="ghost" size="sm" onclick={startEdit}>
          <Pencil class="mr-1 h-4 w-4" />
          Edit
        </Button>
      {/if}
    {/snippet}
  </ScheduleView>
{:else}
  <Card>
    <CardHeader class="pb-3">
      <div class="flex items-center gap-3">
        <div class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg bg-primary/10">
          <Droplet class="h-5 w-5 text-success" />
        </div>
        <div>
          <CardTitle class="text-base">Carb ratios (I:C)</CardTitle>
          <CardDescription size="sm">Grams of carbs per unit of insulin</CardDescription>
        </div>
      </div>
    </CardHeader>
    <CardContent>
      <EmptyState
        art="report-pages"
        size="compact"
        title="No carb ratios configured"
        action={readOnly ? undefined : setCarbRatiosAction}
      />
    </CardContent>
  </Card>
  {#snippet setCarbRatiosAction()}
    <Button variant="outline" size="sm" onclick={startEdit}>Set carb ratios</Button>
  {/snippet}
{/if}
