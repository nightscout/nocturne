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
  import Lock from "@lucide/svelte/icons/lock";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import { EmptyState } from "#lib/components/shared/index.js";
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
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { ProfileDeletionRefusal } from "#lib/api/index.js";
  import ProfileSchedules from "#lib/components/schedule/ProfileSchedules.svelte";
  import { hoursText } from "#lib/utils/count-phrases.svelte.js";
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

  async function handleMakeDefault(profileName: string) {
    defaultingProfile = profileName;
    try {
      await setDefaultProfile(profileName);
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
      case ProfileDeletionRefusal.NamedByProfileSwitch:
        return "A profile switch that is active or planned uses this profile. Switch to another profile or end the switch first, then delete this one. If an app made the switch, change it in that app.";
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

  // Helper to extract data from the summary for a given profile name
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

  // Newest record wins: manual edits create new timestamped records (history-preserving),
  // and reports/alerts also evaluate against the most recent schedule.
  function getTargetRangeForProfile(data: Summary, profileName: string) {
    const matches = (data?.targetRangeSchedules ?? []).filter((t) => t.profileName === profileName);
    if (matches.length === 0) return null;
    return matches.reduce((newest, t) =>
      new Date(t.timestamp ?? 0) > new Date(newest.timestamp ?? 0) ? t : newest
    );
  }
</script>

{#snippet carbsHr(value: number | null | undefined)}
  {#if value == null}
    <p class="font-medium">Not set</p>
    <a
      class="text-xs underline underline-offset-2"
      href="{resolve('/(authenticated)/settings/patient')}#carb-absorption-rate"
    >
      Set the carbs absorbed per hour
    </a>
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

    <RawMmolSchedulesAlert />

    {#if profileNames.length === 0}
      <EmptyState
        art={syringeArtwork}
        variant="dashed"
        title="No profile found"
        headingLevel={3}
        body="Profiles are typically uploaded from your diabetes management app (like AAPS, Loop, or xDrip+). They contain your basal rates, insulin sensitivity factors, and carb ratios."
      >
        {#snippet action()}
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
                {@const isExternal = profileTherapy?.isExternallyManaged === true}
                <a
                  href={resolve(`settings/profile?name=${encodeURIComponent(profileName)}`)}
                  data-sveltekit-reset="false"
                  data-sveltekit-replacestate
                  class="flex items-center gap-3 p-3 rounded-lg border text-left transition-colors
                       {isSelected ? 'border-primary bg-primary/5' : 'hover:bg-accent/50'}"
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
                        {profileName}
                      </span>
                      {#if isDefault}
                        <Badge variant="success">Default</Badge>
                      {/if}
                      {#if getStanding(data, profileName)?.canMakeDefault}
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
                      {#if isExternal}
                        <Badge variant="outline">
                          <Lock class="h-3 w-3" />
                          {profileSourceName(profileTherapy) ?? "External"}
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
          </CardContent>
        </Card>
      {/if}

      <!-- Selected Profile Details -->
      {#if selectedProfileName && therapy}
        {@const isDefault = selectedProfileName === defaultProfileName}
        {@const standing = getStanding(data, selectedProfileName)}
        {@const blockedReason = deleteBlockedReason(standing)}
        {@const sourceName = getDataSourceDisplayName(therapy.dataSource)}
        {@const relayedBy = profileSourceName(therapy)}
        {@const showEnteredBy =
          !!therapy.enteredBy && therapy.enteredBy.toLowerCase() !== sourceName?.toLowerCase()}
        {#if therapy.isExternallyManaged}
          <Alert.Root>
            <Lock class="h-4 w-4" />
            <Alert.Title>
              {#if relayedBy}
                Managed by {relayedBy}
              {:else}
                Managed by an external source
              {/if}
            </Alert.Title>
            <Alert.Description>
              This profile is read-only because it is synced from an external device or service.
              Changes to therapy settings must be made on the source device.
            </Alert.Description>
          </Alert.Root>
        {/if}

        <!-- Profile Overview Card -->
        <Card>
          <CardHeader>
            <div class="flex flex-wrap items-start justify-between gap-3">
              <div class="min-w-0">
                <CardTitle class="flex flex-wrap items-center gap-2">
                  {selectedProfileName}
                  {#if isDefault}
                    <Badge variant="success">Default</Badge>
                  {/if}
                  {#if therapy.isExternallyManaged}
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
                    {#if sourceName}
                      · Synced from {sourceName}
                    {/if}
                  </CardDescription>
                {/if}
              </div>
              <div class="flex flex-col items-end gap-1 shrink-0">
                <div class="flex items-center gap-2">
                  <Button
                    variant="outline"
                    size="sm"
                    onclick={() => openSwitch(selectedProfileName)}>Switch…</Button
                  >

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
            </div>
          </CardHeader>
          <CardContent>
            <div class="grid grid-cols-2 @xl:grid-cols-4 gap-4">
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
                <span class="text-xs text-muted-foreground">DIA</span>
                <p class="font-medium">
                  {therapy.dia == null ? "-" : hoursText(therapy.dia)}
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
          readOnly={!!therapy.isExternallyManaged}
        />

        <ConfirmDialog
          open={confirmingDelete}
          onOpenChange={(open) => (confirmingDelete = open)}
          title="Delete the profile “{selectedProfileName}”?"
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

          {#if therapy.isExternallyManaged}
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

        <!-- Additional Therapy Metadata -->
        <Card variant="muted">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-medium">Profile settings</CardTitle>
          </CardHeader>
          <CardContent>
            <div class="grid grid-cols-2 @xl:grid-cols-4 gap-4 text-sm">
              <div>
                <span class="text-muted-foreground">DIA</span>
                <p class="font-medium">
                  {therapy.dia == null ? "-" : hoursText(therapy.dia)}
                </p>
              </div>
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
          title={`No therapy settings found for profile "${selectedProfileName}"`}
        />
      {/if}
    {/if}
  </div>
{/if}

<ProfileSwitchDialog bind:open={switchDialogOpen} profileName={switchProfileName} />
