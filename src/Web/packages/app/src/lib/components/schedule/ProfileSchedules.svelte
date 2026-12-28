<script lang="ts">
  import type {
    BasalSchedule,
    CarbRatioSchedule,
    InsulinActionTime,
    SensitivitySchedule,
    TargetRangeSchedule,
    WrongUnitRule,
  } from "@nocturne/api-client";
  import ProfileActionTimeCard from "./ProfileActionTimeCard.svelte";
  import ProfileScheduleCard, { type ScheduleKind } from "./ProfileScheduleCard.svelte";

  interface Props {
    profileName: string;
    basal?: BasalSchedule | null;
    carbRatio?: CarbRatioSchedule | null;
    sensitivity?: SensitivitySchedule | null;
    targetRange?: TargetRangeSchedule | null;
    /** The profile's own insulin action time and the one in use now; left out, no card shows it */
    actionTime?: { hours?: number; inUse?: InsulinActionTime };
    /** The id of the profile's newest settings row when the reader can change its values here */
    versionId?: string;
    wrongUnitRules?: WrongUnitRule[];
  }

  let {
    profileName,
    basal,
    carbRatio,
    sensitivity,
    targetRange,
    actionTime,
    versionId,
    wrongUnitRules,
  }: Props = $props();

  let open = $state<ScheduleKind | "actionTime" | null>(null);

  const cards = $derived(
    (
      [
        ["basal", basal?.entries],
        ["carbRatio", carbRatio?.entries],
        ["sensitivity", sensitivity?.entries],
        ["targetRange", targetRange?.entries],
      ] as const
    ).map(([kind, entries]) => ({ kind, entries: entries ?? [] }))
  );
</script>

<div class="grid gap-4 @3xl:grid-cols-2">
  {#each cards as { kind, entries } (`${profileName}:${kind}`)}
    <ProfileScheduleCard
      {kind}
      {profileName}
      {entries}
      {versionId}
      {wrongUnitRules}
      locked={open !== null && open !== kind}
      onediting={(editing) => (open = editing ? kind : null)}
    />
  {/each}
  {#if actionTime}
    {#key profileName}
      <ProfileActionTimeCard
        {profileName}
        hours={actionTime.hours}
        inUse={actionTime.inUse}
        {versionId}
        locked={open !== null && open !== "actionTime"}
        onediting={(editing) => (open = editing ? "actionTime" : null)}
      />
    {/key}
  {/if}
</div>
