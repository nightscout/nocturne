<script lang="ts">
  import Database from "@lucide/svelte/icons/database";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import CheckCircle2 from "@lucide/svelte/icons/circle-check";
  import XCircle from "@lucide/svelte/icons/circle-x";
  import Plug from "@lucide/svelte/icons/plug";
  import Building2 from "@lucide/svelte/icons/building-2";
  import * as tenantRemote from "#lib/api/generated/tenants.generated.remote.js";
  import {
    getTenantConnectors,
    resetTenantCursors,
    getResetJobStatus,
    cancelResetJob,
  } from "#lib/api/generated/connectorAdmins.generated.remote.js";
  import {
    ConnectionStatus,
    ConnectorResetConnectorState,
    ConnectorResetJobState,
    type TenantDto,
    type TenantConnectorsDto,
    type ConnectorResetJobStatus,
  } from "#lib/api/index.js";
  import { fresh } from "#lib/api/fresh-query.js";
  import ConnectionStatusLabel from "#lib/components/connectors/ConnectionStatusLabel.svelte";
  import { syncReasonText } from "#lib/connectors/connector-sync-reason.svelte.js";

  // Tenant list (platform admin)
  let tenants = $state<TenantDto[]>([]);
  let tenantsLoading = $state(true);
  let tenantsError = $state<string | null>(null);

  // Selected tenant + its connectors
  let selectedTenantId = $state<string | undefined>(undefined);
  let connectors = $state<TenantConnectorsDto | null>(null);
  let connectorsLoading = $state(false);
  let connectorsError = $state<string | null>(null);

  // Reset options
  let fromDate = $state<string>(""); // yyyy-MM-dd (optional lower bound)

  // Reset execution
  let confirmOpen = $state(false);
  let resetting = $state(false);
  let cancelling = $state(false);
  let jobStatus = $state<ConnectorResetJobStatus | null>(null);
  let activeJobId = $state<string | null>(null);
  let resetError = $state<string | null>(null);

  // Poll handle so we can stop polling on teardown / completion.
  let pollTimer: ReturnType<typeof setTimeout> | null = null;

  const TERMINAL_STATES = [
    ConnectorResetJobState.Completed,
    ConnectorResetJobState.Failed,
    ConnectorResetJobState.Cancelled,
    ConnectorResetJobState.Interrupted,
  ];
  function isTerminal(state: ConnectorResetJobState | undefined): boolean {
    return state !== undefined && TERMINAL_STATES.includes(state);
  }
  const jobInFlight = $derived(jobStatus !== null && !isTerminal(jobStatus.state));

  const selectedTenant = $derived(tenants.find((t) => t.id === selectedTenantId));

  async function loadTenants() {
    tenantsLoading = true;
    tenantsError = null;
    try {
      tenants = (await fresh(tenantRemote.getAll())) ?? [];
    } catch (err) {
      console.error("Failed to load tenants:", err);
      tenantsError = remoteErrorMessage(err, "Failed to load tenants.");
    } finally {
      tenantsLoading = false;
    }
  }

  // Deferred so this effect does not track what the load reads.
  $effect(() => {
    queueMicrotask(loadTenants);
  });

  async function onTenantChange(value: string | undefined) {
    selectedTenantId = value;
    connectors = null;
    stopPolling();
    jobStatus = null;
    activeJobId = null;
    resetError = null;
    if (!value) return;

    connectorsLoading = true;
    connectorsError = null;
    try {
      // Fetched afresh on each selection, so health is never stale.
      connectors = await fresh(getTenantConnectors(value));
    } catch (err) {
      console.error("Failed to load connectors:", err);
      connectorsError = remoteErrorMessage(err, "Failed to load this tenant's connectors.");
    } finally {
      connectorsLoading = false;
    }
  }

  function stopPolling() {
    if (pollTimer) {
      clearTimeout(pollTimer);
      pollTimer = null;
    }
  }

  async function pollJob() {
    if (!activeJobId) return;
    // Callers that poll on demand (cancelJob) would otherwise leave the pending
    // timer running and end up with two chains, only one of which stopPolling
    // can reach.
    stopPolling();
    try {
      // Fetched afresh each tick.
      const status = await fresh(getResetJobStatus(activeJobId));
      jobStatus = status;

      if (isTerminal(status.state)) {
        stopPolling();
        // Re-fetch the connector list so the admin sees updated sync timestamps.
        if (selectedTenantId) {
          connectors = await fresh(getTenantConnectors(selectedTenantId));
        }
        return;
      }
    } catch (err) {
      // Polling carries on through a failed tick. The warning shows from the
      // first failure until another tenant is chosen or a new reset starts, even
      // if later ticks succeed.
      console.error("Failed to poll reset job:", err);
      resetError = "Lost contact with the reset job. Check the server logs.";
    }
    pollTimer = setTimeout(pollJob, 1500);
  }

  async function runReset() {
    if (!selectedTenantId) return;
    resetting = true;
    resetError = null;
    jobStatus = null;
    stopPolling();
    try {
      // Convert the optional date-only lower bound to an ISO instant.
      const fromIso = fromDate ? new Date(`${fromDate}T00:00:00Z`).toISOString() : null;
      const job = await resetTenantCursors({
        tenantId: selectedTenantId,
        request: {
          from: fromIso,
          dataTypes: null, // first cut resets every supported type
        },
      });
      activeJobId = job.jobId ?? null;
      confirmOpen = false;
      // Kick off polling; the first poll returns the seeded per-connector list.
      await pollJob();
    } catch (err) {
      console.error("Cursor reset failed:", err);
      resetError = describeSubmitError(
        err,
        "Failed to start the cursor reset. Check the server logs for details."
      );
    } finally {
      resetting = false;
    }
  }

  async function cancelJob() {
    if (!activeJobId) return;
    cancelling = true;
    try {
      await cancelResetJob(activeJobId);
      // Reflect the request promptly; the next poll confirms the terminal state.
      await pollJob();
    } catch (err) {
      console.error("Failed to cancel reset job:", err);
      resetError = describeSubmitError(err, "Failed to cancel the reset job.");
    } finally {
      cancelling = false;
    }
  }

  // Stop polling when the page is torn down.
  $effect(() => stopPolling);

  function jobErrorText(code: string): string {
    switch (code) {
      case "connector_reset_failed":
        return "One or more connectors failed. Review the connector details and retry the failed range.";
      case "connector_reset_job_failed":
        return "The reset did not run. Try again.";
      case "connector_reset_tenant_missing":
        return "The tenant no longer exists.";
      default:
        return code;
    }
  }

  function formatTimestamp(value: string | Date | null | undefined): string {
    if (!value) return "Never";
    return formatMediumDateTime(value);
  }

  const hasConnectors = $derived((connectors?.connectors?.length ?? 0) > 0);
</script>

<svelte:head>
  <title>Reset connector cursors - Administration - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl space-y-6 p-3 @md:p-6">
  <div class="flex items-center gap-3">
    <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <Database class="size-6 text-primary" />
    </div>
    <div>
      <h1 class="text-2xl font-bold tracking-tight">Reset connector cursors</h1>
      <p class="text-muted-foreground">
        Re-pull a tenant's connector history after fixing a connector bug
      </p>
    </div>
  </div>

  <Alert.Root>
    <AlertTriangle class="h-4 w-4" />
    <Alert.Title>Heads up</Alert.Title>
    <Alert.Description>
      This forces a full re-pull of history for every configured connector on the selected tenant.
      Re-ingested records dedupe on their idempotency keys, so it is safe to re-run. A large re-pull
      can take several minutes, so it runs as a background job. Progress appears below, and you can
      leave this page while it finishes.
    </Alert.Description>
  </Alert.Root>

  <!-- Tenant picker -->
  <Card>
    <CardHeader>
      <CardTitle class="flex items-center gap-2">
        <Building2 class="h-5 w-5" />
        Target tenant
      </CardTitle>
      <CardDescription>Pick the tenant whose connectors you want to reset</CardDescription>
    </CardHeader>
    <CardContent class="space-y-4">
      {#if tenantsLoading}
        <div class="flex items-center gap-2 text-muted-foreground">
          <Loader2 class="h-4 w-4 animate-spin" />
          Loading tenants...
        </div>
      {:else if tenantsError}
        <Alert.Root variant="destructive">
          <AlertTriangle class="h-4 w-4" />
          <Alert.Description>{tenantsError}</Alert.Description>
        </Alert.Root>
      {:else}
        <div class="space-y-2">
          <Label for="tenant-select">Tenant</Label>
          <Select.Root type="single" value={selectedTenantId} onValueChange={onTenantChange}>
            <Select.Trigger id="tenant-select" class="w-full">
              {selectedTenant
                ? `${selectedTenant.displayName} (${selectedTenant.slug})`
                : "Select a tenant"}
            </Select.Trigger>
            <Select.Content>
              {#each tenants as t (t.id)}
                <Select.Item value={t.id ?? ""} label={`${t.displayName} (${t.slug})`} />
              {/each}
            </Select.Content>
          </Select.Root>
        </div>

        <div class="space-y-2">
          <Label for="from-date">Lower bound (optional)</Label>
          <Input id="from-date" type="date" bind:value={fromDate} class="w-full" />
          <p class="text-xs text-muted-foreground">Leave empty to re-pull all available history.</p>
        </div>
      {/if}
    </CardContent>
  </Card>

  <!-- Connectors + current sync status -->
  {#if selectedTenantId}
    <Card>
      <CardHeader class="flex flex-row items-center justify-between">
        <div>
          <CardTitle class="flex items-center gap-2">
            <Plug class="h-5 w-5" />
            Connectors
          </CardTitle>
          <CardDescription>Current sync status for {selectedTenant?.slug}</CardDescription>
        </div>
        <div class="flex items-center gap-2">
          {#if jobInFlight}
            <Button variant="outline" onclick={cancelJob} disabled={cancelling}>
              {#if cancelling}
                <Loader2 class="mr-2 h-4 w-4 animate-spin" />
              {/if}
              Cancel
            </Button>
          {/if}
          <Button
            onclick={() => (confirmOpen = true)}
            disabled={!hasConnectors || connectorsLoading || resetting || jobInFlight}
          >
            {#if resetting || jobInFlight}
              <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            {:else}
              <RefreshCw class="mr-2 h-4 w-4" />
            {/if}
            Reset cursors
          </Button>
        </div>
      </CardHeader>
      <CardContent class="space-y-3">
        {#if connectorsLoading}
          <div class="flex items-center gap-2 text-muted-foreground">
            <Loader2 class="h-4 w-4 animate-spin" />
            Loading connectors...
          </div>
        {:else if connectorsError}
          <Alert.Root variant="destructive">
            <AlertTriangle class="h-4 w-4" />
            <Alert.Description>{connectorsError}</Alert.Description>
          </Alert.Root>
        {:else if !hasConnectors}
          <p class="text-sm text-muted-foreground">This tenant has no configured connectors.</p>
        {:else}
          {#if jobStatus}
            {@const jobDone = isTerminal(jobStatus.state)}
            <div class="flex items-center gap-2 rounded-lg border bg-muted/40 p-3 text-sm">
              {#if !jobDone}
                <Loader2 class="h-4 w-4 animate-spin text-primary" />
              {:else if jobStatus.state === ConnectorResetJobState.Completed}
                <CheckCircle2 class="h-4 w-4 text-success" />
              {:else}
                <AlertTriangle class="h-4 w-4 text-destructive" />
              {/if}
              <span class="font-medium">{jobStatus.state}</span>
              <span class="text-muted-foreground">
                {jobStatus.completedConnectors} / {jobStatus.totalConnectors} processed
              </span>
              {#if jobStatus.errorMessage}
                <span class="text-destructive">
                  {jobErrorText(jobStatus.errorMessage)}
                </span>
              {/if}
            </div>
          {/if}

          {#each connectors?.connectors ?? [] as c (c.connectorName)}
            {@const progress = jobStatus?.connectors?.find(
              (p) => p.connectorName === c.connectorName
            )}
            <div class="rounded-lg border p-3">
              <div class="flex items-center justify-between">
                <div class="flex items-center gap-2 font-medium">
                  {c.connectorName}
                  <ConnectionStatusLabel status={c.status} />
                </div>
                {#if progress}
                  {#if progress.state === ConnectorResetConnectorState.Succeeded}
                    <span class="flex items-center gap-1 text-sm text-success">
                      <CheckCircle2 class="h-4 w-4" /> Reset
                    </span>
                  {:else if progress.state === ConnectorResetConnectorState.Failed}
                    <span class="flex items-center gap-1 text-sm text-destructive">
                      <XCircle class="h-4 w-4" /> Failed
                    </span>
                  {:else if progress.state === ConnectorResetConnectorState.Running}
                    <span class="flex items-center gap-1 text-sm text-primary">
                      <Loader2 class="h-4 w-4 animate-spin" /> Re-pulling
                    </span>
                  {:else}
                    <span class="text-sm text-muted-foreground">Queued</span>
                  {/if}
                {/if}
              </div>
              <div class="mt-2 grid grid-cols-2 gap-2 text-xs text-muted-foreground">
                <div>
                  <span class="font-medium">Last successful sync:</span>
                  {formatTimestamp(c.lastSuccessfulSync)}
                </div>
                <div>
                  <span class="font-medium">Last attempt:</span>
                  {formatTimestamp(c.lastSyncAttempt)}
                </div>
              </div>
              {#if c.lastErrorReason || c.status === ConnectionStatus.Error}
                <p class="mt-1 text-xs text-destructive">
                  {syncReasonText(c.lastErrorReason, c.sourceEnd, c.lastErrorRead)}
                </p>
              {/if}
              {#if progress?.reason}
                <p class="mt-1 text-xs">
                  {syncReasonText(
                    progress.reason,
                    progress.result?.sourceEnd,
                    progress.result?.failedRead
                  )}
                </p>
              {/if}
            </div>
          {/each}
        {/if}

        {#if resetError}
          <Alert.Root variant="destructive">
            <AlertTriangle class="h-4 w-4" />
            <Alert.Description>{resetError}</Alert.Description>
          </Alert.Root>
        {/if}
      </CardContent>
    </Card>
  {/if}
</div>

<!-- Confirmation -->
<ConfirmDialog
  bind:open={confirmOpen}
  title="Reset cursors for {selectedTenant?.slug}?"
  confirmLabel="Reset cursors"
  busy={resetting}
  onConfirm={runReset}
>
  {#snippet description()}
    This re-pulls history for all {connectors?.connectors?.length ?? 0}
    connector(s) configured on this tenant
    {#if fromDate}
      from {fromDate}
    {:else}
      from the beginning
    {/if}. This starts a background job. You can watch per-connector progress here or leave the page
    while it runs.
  {/snippet}
</ConfirmDialog>
