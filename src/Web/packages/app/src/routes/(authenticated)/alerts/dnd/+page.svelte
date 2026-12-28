<script lang="ts">
  import { untrack } from "svelte";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import {
    get as getDnd,
    update as updateDnd,
  } from "#lib/api/generated/tenantAlertSettings.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import type { TenantAlertSettingsResponse } from "@nocturne/api-client";

  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import {
    Card,
    CardContent,
    CardHeader,
    CardTitle,
    CardDescription,
  } from "#lib/components/ui/card/index.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import BellOff from "@lucide/svelte/icons/bell-off";
  import Save from "@lucide/svelte/icons/save";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import ShieldAlert from "@lucide/svelte/icons/shield-alert";
  import { EditorActionBar } from "#lib/components/layout/index.js";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import { refreshOnReturn } from "#lib/utils/refresh-on-return.svelte.js";
  import { isDndScheduleActiveNow, isDndScheduleConfigured } from "#lib/components/alerts/dnd.js";

  // Manual DND is tenant-wide: it silences every rule that is neither critical
  // nor allowed through DND, for every member. The server gates it on
  // alerts.readwrite.
  const canSetDnd = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "alerts.readwrite")
  );

  const dndQuery = $derived(canSetDnd ? getDnd() : undefined);
  retainQuery(() => dndQuery);
  refreshOnReturn(() => void dndQuery?.refresh());

  let latest = $state<TenantAlertSettingsResponse | null>(null);
  $effect(() => {
    const dnd = dndQuery?.current;
    if (dnd) latest = dnd;
  });
  let scheduleStatus = $derived(
    isDndScheduleActiveNow(latest)
      ? "Scheduled, on now"
      : isDndScheduleConfigured(latest)
        ? "Scheduled"
        : null
  );

  let saving = $state(false);
  let error = $state<string | null>(null);
  let seeded = $state(false);

  let dndManualActive = $state(false);
  let dndManualUntilLocal = $state<string>(""); // datetime-local string
  let dndScheduleEnabled = $state(false);
  let dndScheduleStart = $state("22:00");
  let dndScheduleEnd = $state("06:00");

  // Convert a UTC ISO string into a `datetime-local` input value (YYYY-MM-
  // DDTHH:mm) in the *browser's* local zone — keeps the form usable without
  // re-implementing tz conversion. The save path round-trips back to UTC.
  function isoToLocal(iso: string | Date | null | undefined): string {
    if (!iso) return "";
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return "";
    const pad = (n: number) => String(n).padStart(2, "0");
    return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
  }

  function localToIso(local: string): string | undefined {
    if (!local) return undefined;
    const d = new Date(local);
    return Number.isNaN(d.getTime()) ? undefined : d.toISOString();
  }

  function applyResponse(r: TenantAlertSettingsResponse | null): void {
    latest = r;
    dndManualActive = r?.dndManualActive ?? false;
    dndManualUntilLocal = isoToLocal(r?.dndManualUntil);
    dndScheduleEnabled = r?.dndScheduleEnabled ?? false;
    dndScheduleStart = r?.dndScheduleStart ?? "22:00";
    dndScheduleEnd = r?.dndScheduleEnd ?? "06:00";
  }

  // Seed form state from query results on first successful response. Subsequent
  // refreshes do NOT clobber user edits.
  $effect(() => {
    const dnd = dndQuery?.current;
    if (seeded || dnd === undefined) return;
    untrack(() => {
      applyResponse(dnd ?? null);
      seeded = true;
    });
  });

  async function save(): Promise<void> {
    saving = true;
    error = null;
    try {
      const r = await updateDnd({
        dndManualActive,
        dndManualUntil: localToIso(dndManualUntilLocal),
        dndScheduleEnabled,
        dndScheduleStart: dndScheduleEnabled ? dndScheduleStart : undefined,
        dndScheduleEnd: dndScheduleEnabled ? dndScheduleEnd : undefined,
      });
      applyResponse(r);
    } catch (e) {
      error = describeSubmitError(e, "Failed to save DND settings");
    } finally {
      saving = false;
    }
  }
</script>

<svelte:head>
  <title>Do not disturb · Alerts · Nocturne</title>
</svelte:head>

{#snippet heading()}
  <Button
    type="button"
    variant="ghost"
    size="icon"
    onclick={() => goto(resolve("alerts"))}
    aria-label="Back to alerts"
  >
    <ArrowLeft class="h-4 w-4" />
  </Button>
  <div>
    <h1 class="text-2xl font-bold tracking-tight flex items-center gap-2">
      <BellOff class="h-5 w-5" /> Do not disturb
    </h1>
    <p class="text-sm text-muted-foreground">
      Suppress non-critical alerts. Critical-severity rules and rules opted in via "Allow through
      DND" still fire.
    </p>
  </div>
{/snippet}

<!-- EditorActionBar pins its actions container to the bottom of the viewport below md, so
     without a save action it would leave an empty bar there; the reserved space it asks
     consumers for goes with it. -->
<div
  class="@container container mx-auto max-w-3xl p-3 @md:p-6 space-y-6 {canSetDnd
    ? 'max-md:pb-24'
    : ''}"
>
  {#if canSetDnd}
    <EditorActionBar>
      {#snippet leading()}
        {@render heading()}
      {/snippet}
      {#snippet actions()}
        <Button class="shrink-0" onclick={save} disabled={saving || !seeded}>
          {#if saving}
            <Loader2 class="h-4 w-4 mr-2 animate-spin" />
          {:else}
            <Save class="h-4 w-4 mr-2" />
          {/if}
          Save
        </Button>
      {/snippet}
    </EditorActionBar>
  {:else}
    <div class="mb-6 flex min-w-0 items-center gap-2">
      {@render heading()}
    </div>
  {/if}

  {#if canSetDnd}
    {#if error}
      <div
        class="rounded-md border border-destructive/40 bg-destructive/5 p-3 text-sm text-destructive"
      >
        {error}
      </div>
    {/if}

    <Card>
      <CardHeader>
        <CardTitle>Manual</CardTitle>
        <CardDescription>
          Toggle DND on right now, optionally with an automatic expiry.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="flex items-center justify-between">
          <Label for="dnd-manual">Do not disturb is currently</Label>
          <Switch
            id="dnd-manual"
            checked={dndManualActive}
            onCheckedChange={(c: boolean) => (dndManualActive = c)}
          />
        </div>
        {#if dndManualActive}
          <div class="space-y-2">
            <Label for="dnd-until">Auto-expire (optional)</Label>
            <Input
              id="dnd-until"
              type="datetime-local"
              value={dndManualUntilLocal}
              oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
                (dndManualUntilLocal = e.currentTarget.value)
              }
            />
            <p class="text-xs text-muted-foreground">Leave blank to keep DND on indefinitely.</p>
          </div>
        {/if}
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <div class="flex items-center justify-between gap-2">
          <CardTitle>Schedule</CardTitle>
          {#if scheduleStatus}
            <span class="text-xs text-muted-foreground">{scheduleStatus}</span>
          {/if}
        </div>
        <CardDescription>
          Recurring quiet hours. Cross-midnight windows are allowed.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="flex items-center justify-between">
          <Label for="dnd-schedule">Use a recurring quiet-hours window</Label>
          <Switch
            id="dnd-schedule"
            checked={dndScheduleEnabled}
            onCheckedChange={(c: boolean) => (dndScheduleEnabled = c)}
          />
        </div>
        {#if dndScheduleEnabled}
          <div class="grid gap-4 @sm:grid-cols-2">
            <div class="space-y-2">
              <Label for="dnd-start">From</Label>
              <Input
                id="dnd-start"
                type="time"
                value={dndScheduleStart}
                oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
                  (dndScheduleStart = e.currentTarget.value)
                }
              />
            </div>
            <div class="space-y-2">
              <Label for="dnd-end">To</Label>
              <Input
                id="dnd-end"
                type="time"
                value={dndScheduleEnd}
                oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
                  (dndScheduleEnd = e.currentTarget.value)
                }
              />
            </div>
          </div>
          <p class="text-xs text-muted-foreground">
            Scheduled windows are interpreted in your timezone, set on your

            <a href={resolve("settings/patient")} class="underline">patient record</a>

            .
          </p>
        {/if}
      </CardContent>
    </Card>
  {:else}
    <Card>
      <CardContent class="flex flex-col items-center justify-center py-12 text-center">
        <div
          class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-destructive/10"
        >
          <ShieldAlert class="h-6 w-6 text-destructive" />
        </div>
        <h2 class="text-lg font-semibold">Access denied</h2>
        <p class="mt-2 max-w-sm text-sm text-muted-foreground">
          You do not have permission to change Do not disturb. Contact your tenant administrator for
          access.
        </p>
      </CardContent>
    </Card>
  {/if}
</div>
