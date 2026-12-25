<script lang="ts">
  import { page } from "$app/state";
  import {
    getActivationStatus,
    endActivation,
    renewActivation,
  } from "#lib/api/generated/profileActivations.generated.remote.js";
  import { ProfileActivationOrigin, type ProfileActivationDto } from "@nocturne/api-client";
  import { Card, CardContent, CardHeader, CardTitle } from "#lib/components/ui/card/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import User from "@lucide/svelte/icons/user";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import Plug from "@lucide/svelte/icons/plug";
  import Repeat from "@lucide/svelte/icons/repeat";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { profileActivationSource } from "#lib/utils/profile-activation-label.js";
  import TimeshiftHint from "./TimeshiftHint.svelte";
  import { formatDateTimeCompact, typedPercent } from "#lib/utils/formatting.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { describeSubmitError } from "#lib/forms/index.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";

  const canWrite = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "therapy.readwrite")
  );

  const statusQuery = getActivationStatus(undefined);
  const status = $derived(statusQuery.current);
  const active = $derived(status?.active);
  const recorded = $derived(status?.recorded);
  const ignored = $derived(status?.recordedSwitchesApply === false ? recorded : undefined);

  let busy = $state(false);
  let actionError = $state<string | null>(null);

  // Refetch when a shown activation reaches its end, so a lapsed switch does not stay on screen.
  $effect(() => {
    const ends = [active?.endMills, recorded?.endMills].filter((end): end is number => end != null);
    const timers = ends.map((end) =>
      setTimeout(() => statusQuery.refresh(), Math.max(0, end - Date.now()) + 1000)
    );
    return () => timers.forEach(clearTimeout);
  });

  async function run(action: () => Promise<unknown>, fallback: string) {
    busy = true;
    actionError = null;
    try {
      await action();
    } catch (err) {
      actionError = describeSubmitError(err, fallback);
    } finally {
      busy = false;
    }
  }
</script>

{#snippet badges(activation: ProfileActivationDto)}
  <span class="font-medium">{activation.baseProfileName}</span>
  {#if activation.percentage != null && activation.percentage !== 100}
    <Badge variant="secondary">{typedPercent(activation.percentage)}</Badge>
  {/if}
  {#if activation.timeshiftHours}
    <Badge variant="secondary">
      {activation.timeshiftHours > 0 ? "+" : ""}{activation.timeshiftHours}h
    </Badge>
  {/if}
{/snippet}

{#snippet provenance(activation: ProfileActivationDto)}
  {@const source = profileActivationSource(activation)}
  {@const uploader = source ?? activation.enteredBy}
  <p class="text-xs text-muted-foreground flex flex-wrap items-center gap-1">
    {#if activation.origin === ProfileActivationOrigin.User}
      <User class="h-3 w-3" />
      {#if activation.enteredBy}
        Recorded by {activation.enteredBy}
      {:else}
        Recorded by a person
      {/if}
    {:else if activation.origin === ProfileActivationOrigin.Connector}
      <Plug class="h-3 w-3" />
      {#if source}
        Reported by {source}
      {:else}
        Reported by a connector
      {/if}
    {:else}
      <Smartphone class="h-3 w-3" />
      {#if uploader}
        Uploaded by {uploader}
      {:else}
        Uploaded by an uploader
      {/if}
    {/if}
    &middot; Since {formatDateTimeCompact(activation.startMills)}
    {#if activation.endMills != null}
      &middot; Until {formatDateTimeCompact(activation.endMills)}
    {/if}
  </p>
  {#if activation.notes}
    <p class="text-xs text-muted-foreground">{activation.notes}</p>
  {/if}
{/snippet}

<Card>
  <CardHeader class="pb-3">
    <CardTitle class="text-lg flex items-center gap-2">
      <Repeat class="h-5 w-5" />
      Active profile switch
    </CardTitle>
  </CardHeader>
  <CardContent class="space-y-3">
    {#if statusQuery.error}
      <p class="text-sm text-destructive">
        {remoteErrorMessage(statusQuery.error, "The active switch could not be loaded.")}
      </p>
    {:else if status}
      {#if active}
        <div class="space-y-1">
          <div class="flex flex-wrap items-center gap-2">
            {@render badges(active)}
          </div>
          <TimeshiftHint hours={active.timeshiftHours ?? 0} />
          {@render provenance(active)}
        </div>
      {:else}
        <p class="text-sm text-muted-foreground">
          No switch is active. The default profile applies.
        </p>
      {/if}

      {#if ignored}
        {@const reporter = profileActivationSource(status.reported)}
        <Alert.Root variant="warning">
          <TriangleAlert class="h-4 w-4" />
          <Alert.Title>
            <span class="flex flex-wrap items-center gap-2">{@render badges(ignored)}</span>
          </Alert.Title>
          <Alert.Description>
            {#if reporter}
              This switch is recorded, but Nocturne's calculations follow the profile
              {reporter} reports while it does.
            {:else}
              This switch is recorded, but Nocturne's calculations follow the profile your AID
              system reports while it does.
            {/if}
          </Alert.Description>
        </Alert.Root>
      {/if}

      {#if recorded?.id}
        {@const id = recorded.id}
        {#if status.recordedProfileChanged}
          <p class="text-sm text-muted-foreground">
            {recorded.baseProfileName} has changed since this switch was recorded. The switch keeps
            the schedules it was recorded with.
          </p>
        {/if}
        {#if canWrite}
          <div class="flex flex-wrap gap-2">
            {#if status.recordedProfileChanged}
              <Button
                size="sm"
                disabled={busy}
                onclick={() => run(() => renewActivation(id), "The switch was not recorded again.")}
              >
                Switch again
              </Button>
            {/if}
            <Button
              variant="outline"
              size="sm"
              disabled={busy}
              onclick={() => run(() => endActivation(id), "The switch was not ended.")}
            >
              End switch
            </Button>
          </div>
        {/if}
      {/if}

      {#if actionError}
        <p class="text-sm text-destructive" role="alert">{actionError}</p>
      {/if}
    {/if}
  </CardContent>
</Card>
