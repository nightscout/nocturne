<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import Check from "@lucide/svelte/icons/check";
  import Info from "@lucide/svelte/icons/info";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { FormError } from "#lib/forms/index.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import ProfileSchedules from "#lib/components/schedule/ProfileSchedules.svelte";
  import {
    confirmTherapySettings,
    getTherapyReview,
  } from "#lib/api/generated/setupTherapies.generated.remote.js";
  import { getSetupHub } from "#lib/api/generated/setupHubs.generated.remote.js";
  import { getInsulinActionTime } from "#lib/api/generated/setupDevices.generated.remote.js";
  import { InsulinActionTimeNote } from "#lib/components/patient/index.js";
  import { getPatientRelationship } from "#lib/api/generated/tenantSettings.generated.remote.js";
  import { TherapySource } from "#lib/api/index.js";
  import { patientVoice } from "#lib/onboarding/patient-voice.svelte.js";
  import { formatLongDate } from "#lib/utils/formatting.js";
  import TherapyEntry from "./TherapyEntry.svelte";

  const reviewQuery = getTherapyReview();
  const relationshipQuery = getPatientRelationship();
  const actionTimeQuery = getInsulinActionTime();
  const review = $derived(reviewQuery.current);
  const voice = $derived(patientVoice(relationshipQuery.current));
  const app = $derived(review?.sourceName ?? undefined);

  const profileHref = resolve("/(authenticated)/settings/profile");

  let mismatch = $state(false);
  let conflicted = $state(false);
  let changed = $state(false);
  let rereading = $state(false);
  let confirming = $state(false);
  let error = $state<string | undefined>(undefined);

  async function backToHub() {
    await Promise.all([getSetupHub().refresh(), actionTimeQuery.refresh()]);
    await goto(resolve("setup"));
  }

  async function reread() {
    rereading = true;
    try {
      await Promise.all([reviewQuery.refresh(), actionTimeQuery.refresh()]);
    } finally {
      rereading = false;
    }
  }

  async function confirm(revision: string) {
    confirming = true;
    error = undefined;
    changed = false;
    try {
      await confirmTherapySettings({ revision });
      await backToHub();
    } catch (err) {
      if (errorStatus(err) === 409) {
        await reread();
        changed = true;
      } else error = describeSubmitError(err, "We could not save that.");
    } finally {
      confirming = false;
    }
  }
</script>

{#if reviewQuery.error}
  <p class="text-sm text-destructive">
    {remoteErrorMessage(reviewQuery.error, "We could not load the therapy settings.")}
  </p>
{:else if !review}
  <p class="animate-pulse text-sm text-muted-foreground">Loading therapy settings...</p>
{:else if review.source === TherapySource.None}
  <TherapyEntry
    {voice}
    rules={review.wrongUnitRules ?? []}
    onsaved={backToHub}
    onconflict={async () => {
      conflicted = true;
      await Promise.all([reviewQuery.refresh(), actionTimeQuery.refresh()]);
    }}
    actionTime={actionTimeQuery.current}
  />
{:else if review.source === TherapySource.Unresolved}
  <Alert.Root variant="warning" data-testid="therapy-unresolved">
    <TriangleAlert />
    <Alert.Title>Nocturne cannot find the default profile</Alert.Title>
    <Alert.Description>
      <p>
        There are therapy profiles in Nocturne, but Nocturne cannot find the settings of the one that
        its calculations use. There are no values to check here. Read the settings again, or choose a
        default profile on the profile page.
      </p>
      <div class="flex flex-wrap items-center gap-3">
        <Button variant="outline" size="sm" disabled={rereading} onclick={reread}>
          <RefreshCw class="h-4 w-4" />
          Read again
        </Button>
        <Button variant="link" size="inline" href={profileHref}>
          Open the full profile page
          <ArrowRight class="h-4 w-4" />
        </Button>
      </div>
    </Alert.Description>
  </Alert.Root>
{:else}
  <div
    class="@container flex flex-col gap-6"
    data-testid="therapy-review"
    data-source={review.source}
  >
    {#if conflicted}
      <Alert.Root variant="info" data-testid="therapy-conflict">
        <Info />
        <Alert.Description>
          Therapy settings arrived while you were filling in the form, so what you typed was not
          saved. Here is what arrived.
        </Alert.Description>
      </Alert.Root>
    {/if}
    {#if changed}
      <Alert.Root variant="warning" data-testid="therapy-changed">
        <TriangleAlert />
        <Alert.Description>
          These settings changed after this page showed them, so nothing was confirmed. Check the
          values below again.
        </Alert.Description>
      </Alert.Root>
    {/if}
    <div class="flex flex-col gap-2 text-sm leading-relaxed">
      {#if review.source === TherapySource.Synced}
        <p class="text-base font-medium">
          {#if app}
            This is what Nocturne received from {app}.
          {:else}
            This is what Nocturne received from the app that sends these settings.
          {/if}
        </p>
        <p class="text-muted-foreground">
          Check each schedule against the app. Nocturne shows these settings as they arrive and does
          not change them.
        </p>
      {:else if review.source === TherapySource.Imported}
        <p class="text-base font-medium">
          This is what Nocturne imported from your Nightscout site.
        </p>
        {#if review.lastUpdated}
          <p data-testid="therapy-last-updated">
            Last updated {formatLongDate(review.lastUpdated)}.
          </p>
        {/if}
        <p class="text-muted-foreground">
          {#if voice.kind === "self"}
            Settings change over time. Check these against your app today, or the plan your care
            team gave you.
          {:else if voice.kind === "named"}
            Settings change over time. Check these against {voice.name}'s app today, or the plan
            {voice.name}'s care team gave you.
          {:else}
            Settings change over time. Check these against the app in use today, or the plan from
            the care team.
          {/if}
        </p>
      {:else}
        <p class="text-base font-medium">These are the settings you entered.</p>
      {/if}
      {#if review.settings?.profileName}
        <p data-testid="therapy-profile-name">
          Default profile: <span class="font-medium">{review.settings.profileName}</span>
        </p>
      {/if}
      {#if review.profileInUse}
        <p data-testid="therapy-profile-in-use">
          A profile switch is active, so the calculations use the profile “{review.profileInUse}” now.
          The values below are those of the default profile.
        </p>
      {/if}
    </div>

    <ProfileSchedules
      profileName={review.settings?.profileName ?? "Default"}
      basal={review.basal}
      carbRatio={review.carbRatio}
      sensitivity={review.sensitivity}
      targetRange={review.targetRange}
      readOnly
    />

    {#if actionTimeQuery.current}
      <InsulinActionTimeNote actionTime={actionTimeQuery.current} {voice} />
    {/if}

    {#if mismatch}
      <Alert.Root variant="warning" data-testid="therapy-mismatch">
        <RefreshCw />
        <Alert.Title>Where to fix it</Alert.Title>
        <Alert.Description>
          <p>
            {#if review.source === TherapySource.Synced && app}
              If something here does not match, change it in {app}. If {app} sends its settings again,
              they replace these, so a change made here would not last.
            {:else if review.source === TherapySource.Synced}
              If something here does not match, change it in the app that sent these settings. If
              that app sends its settings again, they replace these.
            {:else if voice.kind === "named"}
              If something here does not match, change it in the app {voice.name} uses now. If that app
              sends its settings to Nocturne, they replace these.
            {:else if voice.kind === "self"}
              If something here does not match, change it in the app you use now. If that app sends
              its settings to Nocturne, they replace these.
            {:else}
              If something here does not match, change it in the app in use now. If that app sends
              its settings to Nocturne, they replace these.
            {/if}
          </p>
          {#if review.source === TherapySource.Imported || !app}
            <p>
              {#if voice.kind === "self"}
                If no app sends your settings to Nocturne, you can find them on the
                <a class="underline underline-offset-2" href={profileHref}>profile page</a> and change
                the target range there. Basal rates, carb ratios and insulin sensitivity cannot be changed
                in Nocturne yet.
              {:else if voice.kind === "named"}
                If no app sends {voice.name}'s settings to Nocturne, you can find them on the
                <a class="underline underline-offset-2" href={profileHref}>profile page</a> and change
                the target range there. Basal rates, carb ratios and insulin sensitivity cannot be changed
                in Nocturne yet.
              {:else}
                If no app sends these settings to Nocturne, you can find them on the
                <a class="underline underline-offset-2" href={profileHref}>profile page</a> and change
                the target range there. Basal rates, carb ratios and insulin sensitivity cannot be changed
                in Nocturne yet.
              {/if}
            </p>
          {/if}
        </Alert.Description>
      </Alert.Root>
    {/if}

    <div class="flex flex-wrap items-center justify-between gap-3">
      <Button variant="link" size="inline" href={profileHref}>
        Open the full profile page
        <ArrowRight class="h-4 w-4" />
      </Button>
      {#if review.source !== TherapySource.Entered && !review.confirmed}
        <div class="flex flex-wrap items-center gap-3">
          <FormError issues={error} />
          {#if !mismatch}
            <Button variant="outline" onclick={() => (mismatch = true)}
              >Something does not match</Button
            >
          {/if}
          <Button
            disabled={confirming || !review.revision}
            onclick={() => review.revision && confirm(review.revision)}
          >
            <Check class="h-4 w-4" />
            This matches my app
          </Button>
        </div>
      {/if}
    </div>
  </div>
{/if}
