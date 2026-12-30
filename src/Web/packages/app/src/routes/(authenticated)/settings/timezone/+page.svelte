<script lang="ts">
  import { page } from "$app/state";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import TimezoneCombobox from "#lib/components/patient/TimezoneCombobox.svelte";
  import Globe from "@lucide/svelte/icons/globe";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import {
    CannotChangeNote,
    EmptyState,
    ReadFailed,
    ReadPending,
  } from "#lib/components/shared/index.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import * as tz from "#lib/api/generated/timezoneTimelines.generated.remote.js";
  import { describeSubmitError, isRefusal } from "#lib/forms/submit-error.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { plural } from "#lib/utils/plural.js";
  import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";
  import { formatDateTime, formatList, formatMediumDate } from "#lib/utils/formatting.js";
  import {
    RecorrectOutcomeKind,
    type RecorrectOutcome,
    type TimezoneTimelineEntry,
  } from "#lib/api/index.js";

  const timelineQuery = tz.getTimeline();
  const entries = $derived<TimezoneTimelineEntry[]>(timelineQuery.current ?? []);

  const questionQuery = tz.getQuestion();
  const question = $derived(questionQuery.current?.question);
  const askedEntry = $derived(entries.find((entry) => entry.id === question?.entryId));

  const connectorsQuery = tz.getConnectors();
  const connectors = $derived(connectorsQuery.current ?? []);
  const connectorNames = $derived(
    formatList(connectors.map((c) => c.displayName ?? c.connectorId ?? ""))
  );
  const canWrite = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "therapy.readwrite")
  );

  const RECORRECTION_POLL_MS = 5_000;
  const recorrectionQuery = $derived(canWrite ? tz.getRecorrection() : undefined);
  const recorrection = $derived(recorrectionQuery?.current);
  refreshOnVisible(
    () => void recorrectionQuery?.refresh().catch(() => {}),
    RECORRECTION_POLL_MS,
    () =>
      !isRefusal(recorrectionQuery?.error) &&
      Boolean(recorrection?.isRunning || recorrectionQuery?.error)
  );

  const browserZone = Intl.DateTimeFormat().resolvedOptions().timeZone;

  let newZone = $state(browserZone);
  let newDate = $state(""); // datetime-local "YYYY-MM-DDTHH:mm"

  let saving = $state(false);
  let answering = $state(false);
  let answerError = $state<string | null>(null);
  let errorMessage = $state<string | null>(null);

  let pendingDelete = $state<TimezoneTimelineEntry | null>(null);
  let recorrectOpen = $state(false);
  let startingRecorrect = $state(false);
  const recorrecting = $derived(startingRecorrect || Boolean(recorrection?.isRunning));
  let recorrectError = $state<string | null>(null);

  // Treat the datetime-local value as a literal wall-clock (never new Date(), which would shift it by
  // the browser offset). The backend stores it as wall-clock regardless of the trailing Z.
  function toWallClockIso(local: string): string {
    const withSeconds = /T\d\d:\d\d$/.test(local) ? `${local}:00` : local;
    return `${withSeconds}Z`;
  }

  function outcomeText(name: string, result: RecorrectOutcome): string {
    switch (result.outcome) {
      case RecorrectOutcomeKind.Resynced:
        return `${name}: re-imported.`;
      case RecorrectOutcomeKind.Waiting:
        return `${name}: not started yet.`;
      case RecorrectOutcomeKind.Running:
        return `${name}: the re-import is in progress.`;
      case RecorrectOutcomeKind.NotSetUp:
        return `${name}: finish the setup of this connection, then try again.`;
      case RecorrectOutcomeKind.CutShort:
        return result.unreadBefore
          ? `${name}: the re-import did not reach all the stored entries. It corrected only entries last changed in ${name} on or after ${formatDateTime(result.unreadBefore)}.`
          : `${name}: the re-import did not reach all the stored entries. It corrected only the entries changed most recently.`;
      default:
        return `${name}: re-import failed.`;
    }
  }

  function corrected(result: RecorrectOutcome): boolean {
    return (
      result.outcome === RecorrectOutcomeKind.Resynced ||
      result.outcome === RecorrectOutcomeKind.CutShort
    );
  }

  function isOrigin(e: TimezoneTimelineEntry): boolean {
    const raw = String(e.effectiveFrom ?? "");
    return raw.startsWith("0001-01-01");
  }

  function formatEffective(e: TimezoneTimelineEntry): string {
    if (isOrigin(e)) return "From the beginning";
    const raw = String(e.effectiveFrom ?? "").replace("Z", "");
    return raw.replace("T", " ").slice(0, 16);
  }

  async function addEntry() {
    if (!newZone || !newDate) return;
    saving = true;
    errorMessage = null;
    try {
      await tz.upsert({ effectiveFrom: toWallClockIso(newDate), timezone: newZone });
      newDate = "";
    } catch (e) {
      errorMessage = describeSubmitError(e, "Failed to add entry");
    } finally {
      saving = false;
    }
  }

  async function answer(timezone: string) {
    if (!askedEntry) return;
    answering = true;
    answerError = null;
    try {
      await tz.upsert({
        id: askedEntry.id,
        effectiveFrom: toWallClockIso(String(askedEntry.effectiveFrom).replace("Z", "")),
        timezone,
      });
    } catch (e) {
      answerError = describeSubmitError(e, "Could not save the timezone.");
    } finally {
      answering = false;
    }
  }

  async function confirmDelete() {
    const entry = pendingDelete;
    pendingDelete = null;
    if (!entry?.id) return;
    try {
      await tz.remove(entry.id);
    } catch (e) {
      errorMessage = describeSubmitError(e, "Failed to delete entry");
    }
  }

  async function runRecorrect() {
    startingRecorrect = true;
    recorrectError = null;
    try {
      await tz.recorrect({});
    } catch (e) {
      recorrectError = describeSubmitError(e, "The re-import did not start.");
    } finally {
      startingRecorrect = false;
    }
  }
</script>

<div class="@container mx-auto max-w-2xl space-y-6 p-4">
  <div class="space-y-1">
    <h1 class="text-xl font-semibold">Timezone history</h1>
    <p class="text-muted-foreground text-sm">
      {#if connectors.length > 0}
        These sources record times in local clock time: {connectorNames}.
      {:else}
        Some sources record times in local clock time.
      {/if}
      {#if canWrite}
        Tell Nocturne where you were over time so that data gets the correct time. Add an entry when
        you move or travel.
      {/if}
      Nocturne handles daylight saving automatically.
    </p>
  </div>

  {#if !canWrite}
    <CannotChangeNote of="page" />
  {:else if question && askedEntry}
    <Card.Root data-testid="timezone-question">
      <Card.Header>
        <Card.Title>Is {askedEntry.timezone} correct?</Card.Title>
      </Card.Header>
      <Card.Content class="space-y-4">
        <p class="text-muted-foreground text-sm">
          {#if question.isGuess}
            Your data did not show which of these timezones is yours. Until you choose one, Nocturne
            uses {askedEntry.timezone}.
          {:else}
            This history starts with {askedEntry.timezone}, but the timezone in your settings is
            {question.choices?.[1]}.
          {/if}
          The clocks in these timezones are not the same all year.
        </p>
        <p class="text-muted-foreground text-sm">
          Your choice applies from the beginning of the history. If you moved, keep
          {askedEntry.timezone}
          and add a location change below.
        </p>
        <div class="flex flex-wrap gap-2">
          {#each question.choices ?? [] as zone (zone)}
            <Button variant="outline" onclick={() => answer(zone)} disabled={answering}>
              {zone === askedEntry.timezone ? `Keep ${zone}` : `Use ${zone}`}
            </Button>
          {/each}
        </div>
        {#if answerError}
          <p role="alert" class="text-destructive text-sm">{answerError}</p>
        {/if}
      </Card.Content>
    </Card.Root>
  {/if}

  <Card.Root>
    <Card.Header>
      <Card.Title>Where you were</Card.Title>
    </Card.Header>
    <Card.Content class="space-y-4">
      {#if timelineQuery.current === undefined && timelineQuery.error}
        <ReadFailed
          compact
          message="Could not load the timezone history. Reload the page to try again."
        />
      {:else if timelineQuery.current === undefined}
        <ReadPending />
      {:else if entries.length === 0}
        <EmptyState
          art="world-globe"
          title="No entries yet"
          body="Your home timezone is filled in automatically on the next sync."
        />
      {:else}
        <ul class="divide-border divide-y">
          {#each entries as entry (entry.id)}
            <li class="flex items-center justify-between gap-3 py-2">
              <div class="flex items-center gap-2">
                <Globe class="text-muted-foreground size-4 shrink-0" />
                <div>
                  <div class="text-sm font-medium">{entry.timezone}</div>
                  <div class="text-muted-foreground text-xs">{formatEffective(entry)}</div>
                </div>
              </div>
              {#if canWrite}
                <Button
                  variant="ghost"
                  size="icon"
                  aria-label="Delete entry"
                  onclick={() => (pendingDelete = entry)}
                >
                  <Trash2 class="size-4" />
                </Button>
              {/if}
            </li>
          {/each}
        </ul>
      {/if}
    </Card.Content>
  </Card.Root>

  {#if canWrite}
    <Card.Root>
      <Card.Header>
        <Card.Title>Add a location change</Card.Title>
      </Card.Header>
      <Card.Content class="space-y-4">
        <div class="grid gap-3 @md:grid-cols-2">
          <div class="space-y-1.5">
            <Label for="tz-zone">Location (timezone)</Label>
            <TimezoneCombobox id="tz-zone" bind:value={newZone} />
          </div>
          <div class="space-y-1.5">
            <Label for="tz-date">Arrived (local date & time)</Label>
            <Input id="tz-date" type="datetime-local" bind:value={newDate} />
          </div>
        </div>

        {#if errorMessage}
          <p class="text-destructive text-sm">{errorMessage}</p>
        {/if}

        <Button onclick={addEntry} disabled={saving || !newDate || !newZone}>
          {#if saving}
            <Loader2 class="size-4 animate-spin" />
          {:else}
            <Plus class="size-4" />
          {/if}
          Add entry
        </Button>
      </Card.Content>
    </Card.Root>

    <Card.Root>
      <Card.Header>
        <Card.Title>Fix already-imported data</Card.Title>
      </Card.Header>
      <Card.Content class="space-y-3">
        {#if connectorsQuery.error}
          <p class="text-destructive text-sm">
            {remoteErrorMessage(connectorsQuery.error, "Could not load the connected sources.")}
          </p>
          <Button variant="outline" onclick={() => connectorsQuery.refresh()}>
            <RefreshCw class="size-4" />
            Try again
          </Button>
        {:else if connectorsQuery.loading}
          <p class="text-muted-foreground text-sm">Loading the connected sources.</p>
        {:else if connectors.length > 0}
          <p class="text-muted-foreground text-sm">
            A change to your timezone history does not correct all the data that is already stored.
            Re-import {connectorNames} data to correct it.
          </p>
        {:else}
          <p class="text-muted-foreground text-sm">
            No connected source can re-import its past data with a changed timezone history.
          </p>
        {/if}
        {#if recorrectError}
          <p class="text-destructive text-sm">{recorrectError}</p>
        {/if}
        {#if recorrectionQuery?.error}
          <p class="text-destructive text-sm">
            {remoteErrorMessage(
              recorrectionQuery.error,
              "Could not load the result of the re-import."
            )}
          </p>
        {/if}
        {#if recorrection?.startedAt}
          <p class="text-muted-foreground text-sm" role="status">
            {#if recorrection.isRunning}
              The re-import is in progress. It continues if you close this page.
            {:else}
              Last re-import: {formatDateTime(recorrection.startedAt)}
            {/if}
          </p>
          {#if recorrection.historyChanged}
            <p class="text-sm">
              Your timezone history changed after this re-import started.
              {#if recorrection.isRunning}
                When it ends, re-import the data again.
              {:else}
                Re-import the data again to correct it.
              {/if}
            </p>
          {/if}
          <ul class="space-y-1 text-sm">
            {#each recorrection.outcomes ?? [] as o (o.connectorId)}
              <li>
                {outcomeText(o.displayName ?? o.connectorId ?? "", o)}
                {#if corrected(o) && o.unreadable}
                  {plural(o.unreadable, [
                    "Nocturne could not read # record. If Nocturne already has a copy of it, the time of that copy did not change.",
                    "Nocturne could not read # records. If Nocturne already has a copy of a record, the time of that copy did not change.",
                  ])}
                {/if}
                {#if corrected(o) && o.unreadableDoses}
                  {plural(o.unreadableDoses, [
                    "Nocturne could not read # dose. If Nocturne already has a copy of it, the time of that copy did not change.",
                    "Nocturne could not read # doses. If Nocturne already has a copy of a dose, the time of that copy did not change.",
                  ])}
                {/if}
              </li>
            {/each}
          </ul>
        {/if}
        {#if connectors.length > 0}
          <Button variant="outline" onclick={() => (recorrectOpen = true)} disabled={recorrecting}>
            {#if recorrecting}
              <Loader2 class="size-4 animate-spin" />
            {:else}
              <RefreshCw class="size-4" />
            {/if}
            Re-import data
          </Button>
        {/if}
      </Card.Content>
    </Card.Root>
  {/if}
</div>

<ConfirmDialog
  open={pendingDelete !== null}
  onOpenChange={(o) => {
    if (!o) pendingDelete = null;
  }}
  title="Delete this entry?"
  confirmLabel="Delete"
  onConfirm={confirmDelete}
>
  {#snippet description()}
    {#if pendingDelete}
      Remove {pendingDelete.timezone} ({formatEffective(pendingDelete)}) from your timezone history.
    {/if}
  {/snippet}
</ConfirmDialog>

<ConfirmDialog
  bind:open={recorrectOpen}
  title="Re-import data?"
  confirmLabel="Re-import"
  onConfirm={runRecorrect}
>
  {#snippet description()}
    Nocturne reads your {connectorNames} data again and corrects the times with your timezone
    history. Stored data is corrected in place and is not duplicated.
    {#each connectors as c (c.connectorId)}
      {#if c.leavesDataBefore}
        <span class="mt-2 block">
          {c.displayName ?? c.connectorId}: the re-import starts at about
          {formatMediumDate(c.leavesDataBefore)}. Data from before then is not changed.
        </span>
      {/if}
    {/each}
  {/snippet}
</ConfirmDialog>
