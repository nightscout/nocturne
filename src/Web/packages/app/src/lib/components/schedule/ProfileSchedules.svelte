<script lang="ts">
  import Droplet from "@lucide/svelte/icons/droplet";
  import TrendingUp from "@lucide/svelte/icons/trending-up";
  import { bgLabel } from "#lib/utils/formatting.js";
  import type {
    BasalSchedule,
    CarbRatioSchedule,
    SensitivitySchedule,
    TargetRangeSchedule,
  } from "@nocturne/api-client";
  import ScheduleView from "./ScheduleView.svelte";
  import BasalCard from "./BasalCard.svelte";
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
  {#key profileName}
    <BasalCard {profileName} schedule={basal ?? null} {readOnly} />
  {/key}

  {#if carbRatio?.entries && carbRatio.entries.length > 0}
    <ScheduleView
      title="Carb ratios (I:C)"
      description="Grams of carbs per unit of insulin"
      unit="g/U"
      icon={Droplet}
      iconClass="text-success"
      entries={carbRatio.entries}
    />
  {/if}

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
