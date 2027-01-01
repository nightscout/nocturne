<script lang="ts">
  import { distinct } from "#lib/utils/collections.js";
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import User from "@lucide/svelte/icons/user";
  import Clock from "@lucide/svelte/icons/clock";
  import Settings from "@lucide/svelte/icons/settings";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Copy from "@lucide/svelte/icons/copy";
  import Lock from "@lucide/svelte/icons/lock";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import { EmptyState, CannotChangeNote } from "#lib/components/shared/index.js";
  import { syringeArtwork } from "#lib/watercolour-icons.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { goto } from "$app/navigation";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import {
    getProfileSummary,
    setDefaultProfile,
    deleteProfileByName,
  } from "#lib/api/generated/profiles.generated.remote.js";
  import { getActivationStatus } from "#lib/api/generated/profileActivations.generated.remote.js";
  import { startQueries } from "#lib/utils/start-queries.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { formatMediumDateTime, relativeAge } from "#lib/utils/formatting.js";
  import { getDataSourceDisplayName } from "#lib/utils/data-source-display.svelte.js";
  import { profileSourceName } from "#lib/utils/profile-manager.svelte.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { ProfileDeletionRefusal, TherapySource, type ProfileOrigin } from "#lib/api/index.js";
  import CopyProfileDialog from "#lib/components/profile/CopyProfileDialog.svelte";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import ProfileSchedules from "#lib/components/schedule/ProfileSchedules.svelte";
  import ProfileSwitchDialog from "#lib/components/profile/ProfileSwitchDialog.svelte";
  import ActiveProfileActivation from "#lib/components/profile/ActiveProfileActivation.svelte";
  import RawMmolSchedulesAlert from "#lib/components/profile/RawMmolSchedulesAlert.svelte";
  import { plural } from "#lib/utils/plural.js";

  type Summary = Awaited<ReturnType<typeof getProfileSummary>>;

  let confirmingDelete = $state(false);
  let deleting = $state(false);
  let deleteError = $state<string | null>(null);
  let defaultingProfile = $state<string | null>(null);
  let switchDialogOpen = $state(false);
  let switchProfileName = $state("");
  let copyDialogOpen = $state(false);
  let defaultError = $state<string | null>(null);

  const granted = $derived(page.data.effectivePermissions ?? []);
  const canWrite = $derived(satisfiesScope(granted, "therapy.readwrite"));

  async function handleMakeDefault(profileName: string) {
    defaultingProfile = profileName;
    defaultError = null;
    try {
      await setDefaultProfile(profileName);
    } catch (err) {
      defaultError = describeSubmitError(err, "We could not change the default profile.");
    } finally {
      defaultingProfile = null;
    }
  }

  async function handleDelete(profileName: string) {
    deleting = true;
    deleteError = null;
    try {
      await deleteProfileByName(profileName);
      confirmingDelete = false;
      // The deleted name is still in the query string, which would render as a
      // profile whose settings have vanished.
      await goto(resolve("settings/profile"), { replace: true, reset: false });
    } catch (err) {
      deleteError = describeSubmitError(err, "We could not delete this profile.");
      if (errorStatus(err) === 409) await summaryQuery.refresh();
    } finally {
      deleting = false;
    }
  }

  type Standing = NonNullable<NonNullable<Summary>["standings"]>[number];

  /** The words for the refusal the server gives. */
  function deleteBlockedReason(standing: Standing | undefined): string | null {
    switch (standing?.deleteRefusal) {
      case ProfileDeletionRefusal.OnlyProfile:
        return "This is your only profile. Add or sync another profile first, then delete this one.";
      case ProfileDeletionRefusal.DefaultProfile:
        return "This is your default profile. Make another profile the default first, then delete this one.";
      case ProfileDeletionRefusal.DefaultLater:
        return `This profile becomes your default profile on ${formatMediumDateTime(standing.defaultFrom)}. Make another profile the default first, then delete this one.`;
      case ProfileDeletionRefusal.DefaultPlanned:
        return `A profile upload with a later start date has this profile as its default. You cannot delete this profile before ${formatMediumDateTime(standing.defaultUntil)}.`;
      default:
        return null;
    }
  }

  function getStanding(data: Summary, profileName: string): Standing | undefined {
    return data?.standings?.find((s) => s.profileName === profileName);
  }

  function openSwitch(profileName: string) {
    switchProfileName = profileName;
    switchDialogOpen = true;
  }

  // Query for profile summary data. Read reactively via .current/.loading/.error
  // rather than an `{#await}` block: only the data-property getters seed the SSR
  // hydration cache. A query consumed solely through its thenable renders on the
  // server but serializes no hydratable, so the client throws
  // hydratable_missing_but_required and falls into the error state.
  const summaryQuery = getProfileSummary(undefined);
  // ActiveProfileActivation reads the same query once the summary has rendered it.
  startQueries(summaryQuery, getActivationStatus(undefined));
  const data = $derived(summaryQuery.current);
  const loadError = $derived(summaryQuery.error);

  const urlProfileName = $derived(page.url.searchParams.get("name"));

  // Extract unique profile names from therapy settings (the canonical source)
  function getProfileNames(data: Summary): string[] {
    return distinct((data?.therapySettings ?? []).map((ts) => String(ts.profileName ?? "Default")));
  }

  // The summary lists each kind newest first, so the first of a name is the version in force.
  function getTherapyForProfile(data: Summary, profileName: string) {
    return (data?.therapySettings ?? []).find((ts) => ts.profileName === profileName) ?? null;
  }

  function getBasalForProfile(data: Summary, profileName: string) {
    return (data?.basalSchedules ?? []).find((b) => b.profileName === profileName) ?? null;
  }

  function getCarbRatioForProfile(data: Summary, profileName: string) {
    return (data?.carbRatioSchedules ?? []).find((c) => c.profileName === profileName) ?? null;
  }

  function getSensitivityForProfile(data: Summary, profileName: string) {
    return (data?.sensitivitySchedules ?? []).find((s) => s.profileName === profileName) ?? null;
  }

  function getTargetRangeForProfile(data: Summary, profileName: string) {
    return (data?.targetRangeSchedules ?? []).find((t) => t.profileName === profileName) ?? null;
  }

  /** Who sends the profile: its own row names it, unless the version in force was entered here. */
  function appOf(
    origin: ProfileOrigin | undefined,
    therapy: Parameters<typeof profileSourceName>[0]
  ): string | null {
    return origin?.valuesEnteredHere ? (origin.sourceName ?? null) : profileSourceName(therapy);
  }

  function getOrigin(data: Summary, profileName: string | null): ProfileOrigin | undefined {
    return (data?.origins ?? []).find((origin) => origin.profileName === profileName);
  }

  function shownName(data: Summary | undefined, profileName: string): string {
    return (data && getOrigin(data, profileName)?.displayName) ?? profileName;
  }
</script>

{#snippet carbsHr(value: number | null | undefined)}
  {#if value == null}
    <p class="font-medium">Not set</p>
    {#if canWrite}
      <a
        class="text-xs underline underline-offset-2"
        href="{resolve('/(authenticated)/settings/patient')}#carb-absorption-rate"
      >
        Set the carbs absorbed per hour
      </a>
    {/if}
  {:else}
    <p class="font-medium">{value} g/hr</p>
  {/if}
{/snippet}

<svelte:head>
  <title>Profile - Nocturne</title>
  <meta name="description" content="Manage your diabetes therapy profile settings" />
</svelte:head>

{#if loadError}
  <div class="@container container mx-auto max-w-4xl p-3 @md:p-6 space-y-6">
    <Card variant="destructive">
      <CardContent class="py-8">
        <div class="text-center space-y-2">
          <h1 class="text-destructive font-medium">Could not load profiles</h1>
          <p class="text-sm text-muted-foreground">
            {remoteErrorMessage(loadError, "An error occurred")}
          </p>
          <Button variant="outline" onclick={() => window.location.reload()}>Try again</Button>
        </div>
      </CardContent>
    </Card>
  </div>
{:else if summaryQuery.loading && !data}
  <div class="@container container mx-auto max-w-4xl p-3 @md:p-6 space-y-6">
    <div class="flex items-center justify-center h-64">
      <div class="animate-pulse text-muted-foreground">Loading profiles...</div>
    </div>
  </div>
{:else if data}
  {@const profileNames = getProfileNames(data)}
  {@const defaultProfileName = data.defaultProfileName ?? null}
  {@const selectedProfileName = urlProfileName ?? defaultProfileName}
  {@const therapy = selectedProfileName ? getTherapyForProfile(data, selectedProfileName) : null}
  {@const basal = selectedProfileName ? getBasalForProfile(data, selectedProfileName) : null}
  {@const carbRatio = selectedProfileName
    ? getCarbRatioForProfile(data, selectedProfileName)
    : null}
  {@const sensitivity = selectedProfileName
    ? getSensitivityForProfile(data, selectedProfileName)
    : null}
  {@const targetRange = selectedProfileName
    ? getTargetRangeForProfile(data, selectedProfileName)
    : null}
  {@const origin = getOrigin(data, selectedProfileName)}
  {@const readOnly = origin !== undefined && !origin.isEditable}
  {@const defaultOrigin = getOrigin(data, defaultProfileName)}
  <div class="@container container mx-auto max-w-4xl p-3 @md:p-6 space-y-6">
    <!-- Header -->
    <div class="flex flex-wrap items-start justify-between gap-2">
      <div class="flex items-center gap-3">
        <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
          <User class="h-6 w-6 text-primary" />
        </div>
        <div>
          <h1 class="text-2xl font-bold tracking-tight">Profile</h1>
          <p class="text-muted-foreground">Your therapy settings and insulin parameters</p>
        </div>
      </div>
      <Badge variant="secondary">
        <Clock class="h-3 w-3" />
        {plural(profileNames.length, ["# profile", "# profiles"])}
      </Badge>
    </div>

    {#if !canWrite}
      <CannotChangeNote of="page" />
    {/if}

    <RawMmolSchedulesAlert wrongUnitRules={data.wrongUnitRules} />

    {#if profileNames.length === 0}
      <EmptyState
        art={syringeArtwork}
        variant="dashed"
        title="No profile found"
        headingLevel={3}
        body="A profile holds your basal rates, carb ratios, insulin sensitivity and target range. Your diabetes app can upload one, or you can enter one here."
      >
        {#snippet action()}
          {#if satisfiesScope(granted, "*")}
            <Button href={resolve("/(unauthenticated)/setup/(guided)/therapy")}>
              Enter a profile
            </Button>
          {/if}
          <Button variant="outline" href="/settings/connectors">
            <Settings class="h-4 w-4 mr-2" />
            Configure data sources
          </Button>
        {/snippet}
      </EmptyState>
    {:else}
      <ActiveProfileActivation />

      <!-- Profile Name Tabs (when there is a profile to choose) -->
      {#if profileNames.length > 1 || therapy === null}
        <Card>
          <CardHeader class="pb-3">
            <CardTitle class="text-lg flex items-center gap-2">
              <User class="h-5 w-5" />
              Profiles
            </CardTitle>
            <CardDescription>Select a profile to view its settings.</CardDescription>
          </CardHeader>
          <CardContent>
            <div class="grid gap-2 @xl:grid-cols-2 @4xl:grid-cols-3">
              {#each profileNames as profileName (profileName)}
                {@const profileTherapy = getTherapyForProfile(data, profileName)}
                {@const isSelected = selectedProfileName === profileName}
                {@const isDefault = profileName === defaultProfileName}
                {@const isExternal = getOrigin(data, profileName)?.isEditable === false}
                <a
                  href={resolve(`settings/profile?name=${encodeURIComponent(profileName)}`)}
                  data-sveltekit-reset="false"
                  data-sveltekit-replacestate
                  class="flex items-center gap-3 p-3 rounded-lg border text-left transition-colors
                       {isSelected
                    ? 'border-primary bg-primary/5 system-mark'
                    : 'hover:bg-accent/50'}"
                >
                  <div
                    class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg
                         {isSelected ? 'bg-primary/10' : 'bg-muted'}"
                  >
                    {#if isExternal}
                      <Lock
                        class="h-5 w-5 {isSelected ? 'text-primary' : 'text-muted-foreground'}"
                      />
                    {:else}
                      <User
                        class="h-5 w-5 {isSelected ? 'text-primary' : 'text-muted-foreground'}"
                      />
                    {/if}
                  </div>
                  <div class="flex-1 min-w-0">
                    <div class="flex flex-wrap items-center gap-2">
                      <span class="font-medium truncate">
                        {shownName(data, profileName)}
                      </span>
                      {#if isDefault}
                        <Badge variant="success">Default</Badge>
                      {/if}
                      {#if canWrite && getStanding(data, profileName)?.canMakeDefault}
                        <Button
                          variant="subtle"
                          size="inline-xs"
                          onclick={(e: MouseEvent) => {
                            e.preventDefault();
                            handleMakeDefault(profileName);
                          }}
                          disabled={defaultingProfile !== null}
                        >
                          {#if defaultingProfile === profileName}
                            Saving...
                          {:else if isDefault}
                            Keep as default
                          {:else}
                            Make default
                          {/if}
                        </Button>
                      {/if}
                      {#if canWrite}
                        <Button
                          variant="subtle"
                          size="inline-xs"
                          onclick={(e: MouseEvent) => {
                            e.preventDefault();
                            openSwitch(profileName);
                          }}
                        >
                          Switch…
                        </Button>
                      {/if}
                      {#if isExternal}
                        <Badge variant="outline">
                          <Lock class="h-3 w-3" />
                          {appOf(getOrigin(data, profileName), profileTherapy) ?? "External"}
                        </Badge>
                      {/if}
                    </div>
                    {#if profileTherapy?.createdAt}
                      <p class="text-xs text-muted-foreground truncate">
                        {relativeAge(profileTherapy.createdAt)}
                      </p>
                    {/if}
                  </div>
                  <ChevronRight
                    class="h-4 w-4 text-muted-foreground shrink-0 {isSelected
                      ? 'text-primary'
                      : ''}"
                  />
                </a>
              {/each}
            </div>
            {#if defaultError}
              <p class="mt-3 text-sm text-destructive" role="alert">{defaultError}</p>
            {/if}
          </CardContent>
        </Card>
      {/if}

      <!-- Selected Profile Details -->
      {#if selectedProfileName && therapy}
        {@const isDefault = selectedProfileName === defaultProfileName}
        {@const standing = getStanding(data, selectedProfileName)}
        {@const blockedReason = deleteBlockedReason(standing)}
        {@const sourceName = getDataSourceDisplayName(therapy.dataSource)}
        {@const relayedBy = appOf(origin, therapy)}
        {@const showEnteredBy =
          !!therapy.enteredBy && therapy.enteredBy.toLowerCase() !== sourceName?.toLowerCase()}
        {#if readOnly}
          <Alert.Root data-testid="profile-read-only">
            <Lock class="h-4 w-4" />
            <Alert.Title>
              {#if origin?.source === TherapySource.Imported}
                Imported from Nightscout
              {:else if origin?.sourceName}
                Managed by {origin.sourceName}
              {:else}
                Managed by another app
              {/if}
            </Alert.Title>
            <Alert.Description>
              <p>
                {#if !canWrite && origin?.source === TherapySource.Imported}
                  You cannot change an imported profile in Nocturne. An app possibly manages these
                  settings.
                {:else if !canWrite && origin?.sourceName}
                  You cannot change this profile in Nocturne. {origin.sourceName} manages these
                  settings.
                {:else if !canWrite}
                  You cannot change this profile in Nocturne. The app that sent it manages these
                  settings.
                {:else if origin?.source === TherapySource.Imported}
                  You cannot change an imported profile in Nocturne. If an app manages these
                  settings, change them in the app. To change them here, copy the profile.
                {:else if origin?.sourceName}
                  You cannot change this profile in Nocturne. Change these settings in
                  {origin.sourceName}. To enter your own values here, copy the profile.
                {:else}
                  You cannot change this profile in Nocturne. Change these settings in the app that
                  sent them. To enter your own values here, copy the profile.
                {/if}
              </p>
              {#if origin?.valuesEnteredHere}
                <p data-testid="profile-values-entered-here">
                  The values below are not the values of the app. They were entered in Nocturne.
                  Nocturne calculates with them because the app sent a version with an earlier date.
                </p>
              {/if}
              {#if canWrite}
                <Button
                  variant="outline"
                  size="sm"
                  class="mt-2"
                  onclick={() => (copyDialogOpen = true)}
                >
                  <Copy class="mr-2 h-4 w-4" />
                  Copy to my own profile
                </Button>
              {/if}
            </Alert.Description>
          </Alert.Root>
        {/if}

        <!-- Profile Overview Card -->
        <Card>
          <CardHeader>
            <div class="flex flex-wrap items-start justify-between gap-3">
              <div class="min-w-0">
                <CardTitle class="flex flex-wrap items-center gap-2">
                  {shownName(data, selectedProfileName)}
                  {#if isDefault}
                    <Badge variant="success">Default</Badge>
                  {/if}
                  {#if readOnly}
                    <Badge variant="outline">
                      <Lock class="h-3 w-3" />
                      Read-only
                    </Badge>
                  {/if}
                </CardTitle>
                {#if therapy.createdAt}
                  <CardDescription>
                    Created {relativeAge(therapy.createdAt)}
                    {#if showEnteredBy}
                      · Entered by {therapy.enteredBy}
                    {/if}
                    {#if sourceName && readOnly && !origin?.valuesEnteredHere}
                      · Synced from {sourceName}
                    {/if}
                  </CardDescription>
                {/if}
              </div>
              {#if canWrite}
                <div class="flex flex-col items-end gap-1 shrink-0">
                  <div class="flex items-center gap-2">
                    <Button
                      variant="outline"
                      size="sm"
                      onclick={() => openSwitch(selectedProfileName)}
                    >
                      Switch…
                    </Button>

                    <Button
                      variant="ghost-destructive"
                      size="sm"
                      disabled={standing?.deleteRefusal !== ProfileDeletionRefusal.None || deleting}
                      onclick={() => {
                        deleteError = null;
                        confirmingDelete = true;
                      }}
                    >
                      <Trash2 class="h-4 w-4 mr-2" />
                      Delete
                    </Button>
                  </div>
                  {#if blockedReason}
                    <p class="text-xs text-muted-foreground max-w-56 text-right">
                      {blockedReason}
                    </p>
                  {/if}
                </div>
              {/if}
            </div>
          </CardHeader>
          <CardContent>
            <div class="grid grid-cols-2 @xl:grid-cols-3 gap-4">
              <div class="space-y-1">
                <span class="text-xs text-muted-foreground">Units</span>
                <p class="font-medium">
                  {therapy.units ?? "mg/dL"}
                </p>
              </div>
              <div class="space-y-1">
                <span class="text-xs text-muted-foreground">Timezone</span>
                <p class="font-medium">
                  {therapy.timezone ?? "Not set"}
                </p>
              </div>
              <div class="space-y-1">
                <span class="text-xs text-muted-foreground">Carbs/hr</span>
                {@render carbsHr(therapy.carbsHr)}
              </div>
            </div>
          </CardContent>
        </Card>

        <ProfileSchedules
          profileName={selectedProfileName}
          {basal}
          {carbRatio}
          {sensitivity}
          {targetRange}
          actionTime={{ hours: therapy.dia, inUse: data.actionTime }}
          versionId={origin?.isEditable && canWrite ? therapy.id : undefined}
          wrongUnitRules={data.wrongUnitRules}
        />

        <ConfirmDialog
          open={confirmingDelete}
          onOpenChange={(open) => (confirmingDelete = open)}
          title="Delete the profile “{shownName(data, selectedProfileName)}”?"
          confirmLabel="Delete profile"
          destructive
          busy={deleting}
          onConfirm={() => handleDelete(selectedProfileName)}
        >
          {#snippet description()}
            This removes its basal rates, carb ratios, insulin sensitivity and target ranges, along
            with their history. Your other profiles are untouched, and nothing about your glucose
            readings or treatments changes.
          {/snippet}

          {#if origin?.source === TherapySource.Synced}
            <Alert.Root>
              <RefreshCw class="h-4 w-4" />
              <Alert.Title>
                {#if relayedBy}
                  {relayedBy} will send this profile again
                {:else}
                  The source device will send this profile again
                {/if}
              </Alert.Title>
              <Alert.Description>
                <div class="space-y-2">
                  <p>
                    {#if relayedBy}
                      This profile is synced from {relayedBy}. Deleting it here does not stop it
                      being sent, so it can reappear the next time that source syncs.
                    {:else}
                      This profile is synced from an external source. Deleting it here does not stop
                      it being sent, so it can reappear the next time that source syncs.
                    {/if}
                  </p>
                  <p>
                    To keep it from coming back, turn off profile syncing for that source, or remove
                    the profile where it lives.
                  </p>
                  <Button variant="outline" size="sm" href="/settings/connectors">
                    <Settings class="h-4 w-4 mr-2" />
                    Manage data sources
                  </Button>
                </div>
              </Alert.Description>
            </Alert.Root>
          {/if}

          {#if deleteError}
            <p class="text-sm text-destructive">{deleteError}</p>
          {/if}
        </ConfirmDialog>

        <CopyProfileDialog
          bind:open={copyDialogOpen}
          profileName={selectedProfileName}
          displayName={shownName(data, selectedProfileName)}
          {profileNames}
          blockedBy={[origin, defaultOrigin].find((o) => o?.updatedRecently)}
          oncopied={(name) =>
            goto(resolve(`settings/profile?name=${encodeURIComponent(name)}`), { reset: false })
          }
        />

        <!-- Additional Therapy Metadata -->
        <Card variant="muted">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-medium">Profile settings</CardTitle>
          </CardHeader>
          <CardContent>
            <div class="grid grid-cols-2 @xl:grid-cols-3 gap-4 text-sm">
              <div>
                <span class="text-muted-foreground">Carbs/hr</span>
                {@render carbsHr(therapy.carbsHr)}
              </div>
              <div>
                <span class="text-muted-foreground">Delay</span>
                <p class="font-medium">{therapy.delay ?? "-"} min</p>
              </div>
              <div>
                <span class="text-muted-foreground">Units</span>
                <p class="font-medium">{therapy.units ?? "-"}</p>
              </div>
            </div>
          </CardContent>
        </Card>
      {:else if selectedProfileName}
        <!-- Profile selected but no therapy settings found -->
        <EmptyState
          art={syringeArtwork}
          variant="dashed"
          title="No therapy settings found for this profile"
        />
      {/if}
    {/if}
  </div>
{/if}

<ProfileSwitchDialog
  bind:open={switchDialogOpen}
  profileName={switchProfileName}
  displayName={shownName(data, switchProfileName)}
/>
