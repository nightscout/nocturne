<script lang="ts" module>
  export type ScheduleKind = "basal" | "carbRatio" | "sensitivity" | "targetRange";
</script>

<script lang="ts">
  import { EmptyState } from "#lib/components/shared/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Activity from "@lucide/svelte/icons/activity";
  import Droplet from "@lucide/svelte/icons/droplet";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Target from "@lucide/svelte/icons/target";
  import TrendingUp from "@lucide/svelte/icons/trending-up";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { onDestroy } from "svelte";
  import type { Icon } from "@lucide/svelte";
  import ScheduleView from "./ScheduleView.svelte";
  import ScheduleEditor from "./ScheduleEditor.svelte";
  import { editProfile, getProfileSummary } from "#lib/api/generated/profiles.generated.remote.js";
  import { TherapyGlucoseField, type WrongUnitRule } from "#lib/api/index.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { getUnitLabel } from "#lib/utils/formatting.js";
  import { wrongUnitWarning } from "#lib/utils/wrong-unit.svelte.js";

  interface Entry {
    time?: string;
    value?: number;
    low?: number;
    high?: number;
  }

  interface Props {
    kind: ScheduleKind;
    profileName: string;
    /** The profile's entries now; glucose values are in mg/dL */
    entries: Entry[];
    /**
     * The id of the settings row these values were read with, for a profile that can be changed
     * here. Without it the card only shows the schedule.
     */
    versionId?: string;
    wrongUnitRules?: WrongUnitRule[];
    /**
     * Another schedule of the profile is open: each save makes a new version, so only one is edited
     * at a time
     */
    locked?: boolean;
    /** Told when the editor opens and closes */
    onediting?: (editing: boolean) => void;
  }

  let {
    kind,
    profileName,
    entries,
    versionId,
    wrongUnitRules = [],
    locked = false,
    onediting,
  }: Props = $props();

  interface Look {
    title: string;
    description: string;
    icon: typeof Icon;
    iconClass?: string;
    empty: string;
    add: string;
    saveError: string;
  }

  const look = $derived.by((): Look => {
    switch (kind) {
      case "basal":
        return {
          title: "Basal rates",
          description: "Background insulin delivery rates",
          icon: Activity,
          empty: "No basal rates set",
          add: "Set the basal rates",
          saveError: "We could not save the basal rates.",
        };
      case "carbRatio":
        return {
          title: "Carb ratios (I:C)",
          description: "Grams of carbs per unit of insulin",
          icon: Droplet,
          iconClass: "text-success",
          empty: "No carb ratio set",
          add: "Set a carb ratio",
          saveError: "We could not save the carb ratios.",
        };
      case "sensitivity":
        return {
          title: "Insulin sensitivity (ISF)",
          description: "BG drop per unit of insulin",
          icon: TrendingUp,
          empty: "No insulin sensitivity set",
          add: "Set the insulin sensitivity",
          saveError: "We could not save the insulin sensitivity.",
        };
      case "targetRange":
        return {
          title: "Target range",
          description: "Desired blood glucose range",
          icon: Target,
          iconClass: "text-glucose-in-range-text",
          empty: "No target range set",
          add: "Set the target range",
          saveError: "We could not save the target range.",
        };
    }
  });

  const glucose = $derived(kind === "sensitivity" || kind === "targetRange");

  /**
   * What the open editor edits: the units its values are typed in and the version they were read
   * from. Both stay as they were when it opened, so a change of either meanwhile cannot relabel
   * what was typed or hide a conflict.
   */
  let editing = $state.raw<{ units: "mg/dl" | "mmol"; versionId: string } | null>(null);
  const units = $derived(editing?.units ?? glucoseUnits.current);

  const unit = $derived.by(() => {
    switch (kind) {
      case "basal":
        return "U/hr";
      case "carbRatio":
        return "g/U";
      case "sensitivity":
        return `${getUnitLabel(units)}/U`;
      case "targetRange":
        return getUnitLabel(units);
    }
  });
  const step = $derived(kind === "basal" ? 0.05 : glucose && units === "mg/dl" ? 1 : 0.1);
  const warning = $derived(
    glucose
      ? wrongUnitWarning(
          wrongUnitRules,
          kind === "sensitivity" ? TherapyGlucoseField.Sensitivity : TherapyGlucoseField.Target,
          units
        )
      : undefined
  );

  // The card goes away with its editor open when another profile is selected.
  let gone = false;
  onDestroy(() => {
    if (editing) onediting?.(false);
    gone = true;
  });

  let refusal = $state<string | null>(null);

  function edit() {
    if (!versionId) return;
    refusal = null;
    editing = { units: glucoseUnits.current, versionId };
    onediting?.(true);
  }

  function close() {
    if (gone) return;
    editing = null;
    onediting?.(false);
  }

  async function save(typed: Entry[]) {
    if (!editing) return;
    const change = {
      profileName,
      versionId: editing.versionId,
      glucoseUnits: editing.units,
      [kind]: typed.map((e) =>
        kind === "targetRange"
          ? { time: e.time ?? "", low: e.low, high: e.high }
          : { time: e.time ?? "", value: e.value }
      ),
    };
    try {
      await editProfile(change);
    } catch (err) {
      if (errorStatus(err) !== 409) throw err;
      // The refusal tells the person to check the values, so the card shows the ones stored now.
      await getProfileSummary(undefined)
        .refresh()
        .catch(() => {});
      close();
      refusal = describeSubmitError(err, look.saveError);
      return;
    }
    close();
  }
</script>

{#snippet note()}
  <Alert.Root variant="warning">
    <TriangleAlert class="h-4 w-4" />
    <Alert.Description>
      Other apps can read this profile. An app that imports its settings from Nocturne can dose with
      these values.
    </Alert.Description>
  </Alert.Root>
  <p class="text-xs text-muted-foreground">
    {#if entries.length > 0}
      The new values apply from now. Earlier dates keep the values they had.
    {:else}
      The values apply from now, and also to earlier dates, because this profile had no values for
      them.
    {/if}
    A profile switch that runs now keeps its own values until it ends.
  </p>
{/snippet}

{#snippet refused()}
  {#if refusal}
    <p class="text-sm text-destructive" role="alert">{refusal}</p>
  {/if}
{/snippet}

{#if editing}
  <ScheduleEditor
    title={look.title}
    description={look.description}
    {unit}
    icon={look.icon}
    iconClass={look.iconClass}
    range={kind === "targetRange"}
    {entries}
    {glucose}
    {step}
    allowZero={kind === "basal"}
    {warning}
    {note}
    {save}
    cancel={close}
    saveErrorMessage={look.saveError}
  />
{:else if entries.length > 0}
  <div class="space-y-2">
    {@render refused()}
    <ScheduleView
      title={look.title}
      description={look.description}
      {unit}
      icon={look.icon}
      iconClass={look.iconClass}
      {entries}
      sourceUnits={glucose ? "mg/dl" : undefined}
    >
      {#snippet actions()}
        {#if versionId}
          <Button
            variant="ghost"
            size="sm"
            aria-label="Edit {look.title}"
            disabled={locked}
            onclick={edit}
          >
            <Pencil class="mr-1 h-4 w-4" />
            Edit
          </Button>
        {/if}
      {/snippet}
    </ScheduleView>
  </div>
{:else}
  {@const HeaderIcon = look.icon}
  <Card>
    <CardHeader class="pb-3">
      <div class="flex items-center gap-3">
        <div class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg bg-primary/10">
          <HeaderIcon class="h-5 w-5 {look.iconClass ?? 'text-primary'}" />
        </div>
        <div>
          <CardTitle class="text-base">{look.title}</CardTitle>
          <CardDescription size="sm">{look.description}</CardDescription>
        </div>
      </div>
    </CardHeader>
    <CardContent>
      {@render refused()}
      <EmptyState
        art="report-pages"
        size="compact"
        title={look.empty}
        action={versionId ? add : undefined}
      />
    </CardContent>
  </Card>
  {#snippet add()}
    <Button variant="outline" size="sm" disabled={locked} onclick={edit}>{look.add}</Button>
  {/snippet}
{/if}
