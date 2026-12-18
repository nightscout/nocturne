<script lang="ts">
  import Activity from "@lucide/svelte/icons/activity";
  import TrendingUp from "@lucide/svelte/icons/trending-up";
  import { bgLabel } from "#lib/utils/formatting.js";
  import type {
    BasalSchedule,
    CarbRatioSchedule,
    SensitivitySchedule,
    TargetRangeSchedule,
  } from "@nocturne/api-client";
  import ScheduleView from "./ScheduleView.svelte";
  import CarbRatioCard from "./CarbRatioCard.svelte";
  import TargetRangeCard from "./TargetRangeCard.svelte";

  interface Props {
    profileName: string;
    basal?: BasalSchedule | null;
    carbRatio?: CarbRatioSchedule | null;
    sensitivity?: SensitivitySchedule | null;
    targetRange?: TargetRangeSchedule | null;
    readOnly?: boolean;
  }

  let {
    profileName,
    basal,
    carbRatio,
    sensitivity,
    targetRange,
    readOnly = false,
  }: Props = $props();
</script>

<div class="grid gap-4 @3xl:grid-cols-2">
  {#if basal?.entries && basal.entries.length > 0}
    <ScheduleView
      title="Basal rates"
      description="Background insulin delivery rates"
      unit="U/hr"
      icon={Activity}
      entries={basal.entries}
    />
  {/if}

  {#key profileName}
    <CarbRatioCard {profileName} schedule={carbRatio ?? null} {readOnly} />
  {/key}

  {#if sensitivity?.entries && sensitivity.entries.length > 0}
    <ScheduleView
      title="Insulin sensitivity (ISF)"
      description="BG drop per unit of insulin"
      unit="{bgLabel()}/U"
      icon={TrendingUp}
      entries={sensitivity.entries}
      sourceUnits="mg/dl"
    />
  {/if}

  <TargetRangeCard {profileName} schedule={targetRange ?? null} {readOnly} />
</div>
