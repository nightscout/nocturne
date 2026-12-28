<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { hoursText } from "#lib/utils/count-phrases.svelte.js";
  import { InsulinActionTimeSource, type InsulinActionTime } from "#lib/api/index.js";
  import type { PatientVoice } from "#lib/onboarding/patient-voice.svelte.js";

  interface Props {
    /** From the server's resolver, so the note names the value insulin on board really uses. */
    actionTime: InsulinActionTime;
    voice: PatientVoice;
  }

  let { actionTime, voice }: Props = $props();

  const duration = $derived(hoursText(actionTime.hours ?? 0));
  const insulin = $derived(actionTime.primaryInsulinName);
  const canChange = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "therapy.readwrite")
  );
  const patientSettingsHref = resolve("/(authenticated)/settings/patient");
</script>

{#snippet whereToChange()}
  {#if canChange}
    You can change the time in
    <a class="underline" href={patientSettingsHref}>patient settings</a>.
  {/if}
{/snippet}

<p class="text-xs text-muted-foreground" data-testid="action-time" data-source={actionTime.source}>
  {#if actionTime.source === InsulinActionTimeSource.PrimaryInsulin}
    {#if voice.kind === "self"}
      Nocturne uses the action time of {insulin}, {duration}, for insulin on board and predictions,
      in place of the value in your profile. It does not change your pump or AID app.
      {@render whereToChange()}
      Check the time with your care team.
    {:else if voice.kind === "named"}
      Nocturne uses the action time of {insulin}, {duration}, for insulin on board and predictions,
      in place of the value in {voice.name}'s profile. It does not change {voice.name}'s pump or AID
      app.
      {@render whereToChange()}
      Check the time with the care team.
    {:else}
      Nocturne uses the action time of {insulin}, {duration}, for insulin on board and predictions,
      in place of the profile's value. It does not change the pump or AID app.
      {@render whereToChange()}
      Check the time with the care team.
    {/if}
  {:else if actionTime.source === InsulinActionTimeSource.ExternalProfile}
    {#if voice.kind === "self"}
      Your profile is managed by another app, so Nocturne uses its action time, {duration}, for
      insulin on board and predictions.
    {:else if voice.kind === "named"}
      {voice.name}'s profile is managed by another app, so Nocturne uses its action time,
      {duration}, for insulin on board and predictions.
    {:else}
      The profile is managed by another app, so Nocturne uses its action time, {duration}, for
      insulin on board and predictions.
    {/if}
    {#if insulin}
      That value is used instead of the action time of {insulin}.
    {/if}
  {:else if actionTime.source === InsulinActionTimeSource.Profile}
    {#if voice.kind === "self"}
      Nocturne uses the action time in your profile, {duration}, for insulin on board and
      predictions. Once a rapid-acting insulin is set in Devices, its action time is used instead.
    {:else if voice.kind === "named"}
      Nocturne uses the action time in {voice.name}'s profile, {duration}, for insulin on board and
      predictions. Once a rapid-acting insulin is set in Devices, its action time is used instead.
    {:else}
      Nocturne uses the action time in the profile, {duration}, for insulin on board and
      predictions. Once a rapid-acting insulin is set in Devices, its action time is used instead.
    {/if}
  {:else if insulin && actionTime.insulinNotPrimary}
    {insulin} is not the primary insulin, so Nocturne cannot calculate insulin on board or
    predictions. Make {insulin} the primary insulin in Devices to use its action time.
  {:else if insulin}
    {insulin} has no action time, so Nocturne cannot calculate insulin on board or predictions. Set
    its action time in Devices.
  {:else if voice.kind === "self"}
    You have not set an insulin, so Nocturne cannot calculate your insulin on board or predictions.
    Set your rapid-acting insulin in Devices.
  {:else if voice.kind === "named"}
    No insulin is set for {voice.name}, so Nocturne cannot calculate {voice.name}'s insulin on board
    or predictions. Set {voice.name}'s rapid-acting insulin in Devices.
  {:else}
    No insulin is set, so Nocturne cannot calculate insulin on board or predictions. Set a
    rapid-acting insulin in Devices.
  {/if}
</p>
