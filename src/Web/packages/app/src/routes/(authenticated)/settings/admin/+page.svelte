<script lang="ts">
  import { onMount, untrack } from "svelte";
  import { page } from "$app/state";
  import { Card, CardContent } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import {
    ConfirmRequest,
    ConfirmRequestDialog,
    type ConfirmQuestion,
  } from "#lib/components/ui/confirm-dialog/index.js";
  import Shield from "@lucide/svelte/icons/shield";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Bot from "@lucide/svelte/icons/bot";
  import ListChecks from "@lucide/svelte/icons/list-checks";
  import Send from "@lucide/svelte/icons/send";
  import * as rolesRemote from "#lib/api/generated/roles.generated.remote.js";
  import * as oidcRemote from "#lib/api/generated/oidcProviderAdmins.generated.remote.js";
  import * as platformSettingsRemote from "#lib/api/generated/platformSettings.generated.remote.js";
  import * as jobLedgerRemote from "#lib/api/generated/jobLedgers.generated.remote.js";
  import * as usageReportRemote from "#lib/api/generated/usageReportAdmins.generated.remote.js";
  import * as relayRemote from "#lib/api/generated/relayAdmins.generated.remote.js";
  import IntegrationsTabContent from "#lib/components/admin/IntegrationsTabContent.svelte";
  import OidcProvidersTabContent from "#lib/components/admin/OidcProvidersTabContent.svelte";
  import JobsTabContent from "#lib/components/admin/JobsTabContent.svelte";
  import UsageReportTabContent from "#lib/components/admin/UsageReportTabContent.svelte";
  import OidcProviderDialog from "#lib/components/admin/OidcProviderDialog.svelte";
  import { withLockoutOverride } from "#lib/components/admin/lockout-override.svelte.js";
  import { runProviderAction } from "#lib/components/admin/provider-action.svelte.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import type {
    TenantRoleDto,
    OidcProviderResponse,
    PlatformSettingsSummary,
    CreateOidcProviderRequest,
    JobLedgerListing,
    RelayStatus,
    UsageReportStatus,
  } from "#lib/api/index.js";
  import { RelayConnectionPhase } from "#lib/api/index.js";
  import { fresh } from "#lib/api/fresh-query.js";
  import { createMessageState } from "#lib/hooks/message-state.svelte.js";

  // State
  const requestedTab = page.url.searchParams.get("tab");
  let activeTab = $state(
    requestedTab === "integrations" || requestedTab === "jobs" || requestedTab === "usage-report"
      ? requestedTab
      : "identity-providers"
  );
  let loading = $state(true);
  let error = $state<string | null>(null);

  let roles = $state<TenantRoleDto[]>([]);
  let platformSettings = $state<PlatformSettingsSummary[]>([]);
  let relayStatus = $state<RelayStatus | null>(null);

  // ============================================================================
  // Identity Providers (OIDC) state
  // ============================================================================
  let oidcProviders = $state<OidcProviderResponse[]>([]);
  let oidcConfigManaged = $state(false);
  let oidcLoading = $state(false);
  let oidcError = $state<string | null>(null);
  const oidcMessage = createMessageState({ clearAfterMs: 3000 });

  // Provider dialog
  let isProviderDialogOpen = $state(false);
  let editingProvider = $state<OidcProviderResponse | null>(null);

  const deletion = new ConfirmRequest();
  // Apart from the deletion: a refusal can arrive while the person answers about another provider.
  const lockout = new ConfirmRequest();
  const askLockout = (question: ConfirmQuestion) => lockout.ask(question);

  function openCreateProviderDialog() {
    editingProvider = null;
    isProviderDialogOpen = true;
  }

  function openEditProviderDialog(p: OidcProviderResponse) {
    editingProvider = p;
    isProviderDialogOpen = true;
  }

  async function loadOidcData() {
    oidcLoading = true;
    oidcError = null;
    try {
      const [managed, providers] = await Promise.all([
        fresh(oidcRemote.getConfigManaged()),
        fresh(oidcRemote.getAll()),
      ]);
      oidcConfigManaged = managed?.isConfigManaged ?? false;
      oidcProviders = providers ?? [];
      oidcMessage.clear();
      // The Identity Providers tab is hidden when config-managed; fall back to Integrations.
      if (oidcConfigManaged && activeTab === "identity-providers") {
        activeTab = "integrations";
      }
    } catch (err) {
      console.error("Failed to load OIDC providers:", err);
      oidcError = remoteErrorMessage(err, "Failed to load identity providers");
    } finally {
      oidcLoading = false;
    }
  }

  async function saveProvider(providerData: CreateOidcProviderRequest): Promise<boolean> {
    try {
      const id = editingProvider?.id;
      if (id) {
        const saved = await withLockoutOverride(
          "disable",
          editingProvider?.name,
          (force) => oidcRemote.update({ id, request: providerData, force }),
          askLockout
        );
        if (!saved) return false;
      } else {
        await oidcRemote.create(providerData);
      }
      await loadOidcData();
      return true;
    } catch (err: unknown) {
      console.error("Failed to save provider:", err);
      throw err;
    }
  }

  async function deleteProvider(p: OidcProviderResponse) {
    const id = p.id;
    if (!id) return;
    const confirmed = await deletion.ask({
      title: `Delete provider "${p.name}"?`,
      confirmLabel: "Delete",
      destructive: true,
    });
    if (!confirmed) return;
    await providerAction(
      () =>
        withLockoutOverride(
          "delete",
          p.name,
          (force) => oidcRemote.remove({ id, force }),
          askLockout
        ),
      "Failed to delete provider."
    );
  }

  async function toggleProvider(p: OidcProviderResponse) {
    const id = p.id;
    if (!id) return;
    await providerAction(async () => {
      if (!p.isEnabled) {
        await oidcRemote.enable(id);
        return true;
      }
      return withLockoutOverride(
        "disable",
        p.name,
        (force) => oidcRemote.disable({ id, force }),
        askLockout
      );
    }, "Failed to change whether this provider is enabled.");
  }

  async function providerAction(run: () => Promise<boolean>, failure: string) {
    if (await runProviderAction(oidcMessage, run, failure)) await loadOidcData();
  }

  let jobs = $state<JobLedgerListing | null>(null);
  let jobsLoading = $state(false);
  let jobsError = $state<string | null>(null);

  async function loadJobs() {
    jobsLoading = true;
    jobsError = null;
    try {
      jobs = await fresh(jobLedgerRemote.list());
    } catch (err) {
      console.error("Failed to load jobs:", err);
      jobsError = remoteErrorMessage(err, "Failed to load the background jobs.");
    } finally {
      jobsLoading = false;
    }
  }

  let usageReport = $state<UsageReportStatus | null>(null);
  let usageReportLoading = $state(false);
  let usageReportError = $state<string | null>(null);

  async function loadUsageReport() {
    usageReportLoading = true;
    usageReportError = null;
    try {
      usageReport = await fresh(usageReportRemote.getUsageReport());
    } catch (err) {
      console.error("Failed to load the usage report:", err);
      usageReportError = remoteErrorMessage(err, "Could not load the usage report.");
    } finally {
      usageReportLoading = false;
    }
  }

  async function setUsageTrackingOptOut(optedOut: boolean) {
    await usageReportRemote.setUsageTrackingOptOut({ optedOut });
    await loadUsageReport();
  }

  // Load data
  async function loadData() {
    loading = true;
    error = null;
    try {
      const [rols, platformSettingsList] = await Promise.all([
        fresh(rolesRemote.getRoles()),
        fresh(platformSettingsRemote.getAll()),
      ]);
      await loadOidcData();
      roles = rols || [];
      platformSettings = platformSettingsList ?? [];
    } catch (err) {
      console.error("Failed to load admin data:", err);
      error = remoteErrorMessage(err, "Failed to load admin data");
    } finally {
      loading = false;
    }
  }

  /** A failed read shows the relay card without a status; the rest of the page still loads. */
  async function loadRelay() {
    try {
      relayStatus = await fresh(relayRemote.getRelayStatus());
    } catch (err) {
      console.error("Failed to read the relay status:", err);
      relayStatus = null;
    }
  }

  onMount(() => {
    void loadData();
    void loadRelay();
  });

  // The server polls the relay while a connect waits for approval; this shows when it is approved.
  $effect(() => {
    if (relayStatus?.phase !== RelayConnectionPhase.Pending) return;
    const timer = setInterval(() => void loadRelay(), 5000);
    return () => clearInterval(timer);
  });

  const relay = {
    get status() {
      return relayStatus;
    },
    onConnect: async () => {
      relayStatus = await relayRemote.connectRelay();
    },
    onCancel: async () => {
      await relayRemote.cancelRelayConnect();
      await loadRelay();
    },
    onDisconnect: async () => {
      const result = await relayRemote.disconnectRelay();
      await loadRelay();
      return result;
    },
    onSetSignIn: async (on: boolean) => {
      await relayRemote.setRelaySignIn({ on });
      await loadRelay();
    },
    onCheck: async () => {
      const result = await relayRemote.checkRelayPlan();
      if (result.status) relayStatus = result.status;
      return result;
    },
  };

  // The ledger is read only once its tab is opened.
  $effect(() => {
    if (activeTab === "jobs")
      untrack(() => {
        if (jobs === null && !jobsLoading) void loadJobs();
      });
  });

  $effect(() => {
    if (activeTab === "usage-report")
      untrack(() => {
        if (usageReport === null && !usageReportLoading) void loadUsageReport();
      });
  });

  // ============================================================================
  // Platform settings handlers
  // ============================================================================

  async function handlePlatformSettingsSave(
    category: string,
    enabled: boolean,
    fields: Record<string, string>
  ) {
    await platformSettingsRemote.upsert({ category, request: { enabled, fields } });
    const updated = await fresh(platformSettingsRemote.getAll());
    if (updated) platformSettings = updated;
  }

  async function handlePlatformSettingsDelete(category: string) {
    await platformSettingsRemote.remove(category);
    const updated = await fresh(platformSettingsRemote.getAll());
    if (updated) platformSettings = updated;
  }
</script>

<svelte:head>
  <title>Administration - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto p-3 @md:p-6 max-w-5xl">
  <!-- Header -->
  <div class="flex items-center gap-3">
    <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <Shield class="h-6 w-6 text-primary" />
    </div>
    <div>
      <h1 class="text-2xl font-bold tracking-tight">Administration</h1>
      <p class="text-muted-foreground">
        Manage identity providers, integrations, background jobs, and the usage report
      </p>
    </div>
  </div>

  {#if loading}
    <div class="flex items-center justify-center py-12">
      <Loader2 class="h-8 w-8 animate-spin text-muted-foreground" />
    </div>
  {:else if error}
    <Card variant="destructive">
      <CardContent class="py-6 text-center">
        <AlertTriangle class="h-8 w-8 text-destructive mx-auto mb-2" />
        <p class="text-destructive">{error}</p>
        <Button variant="outline" class="mt-4" onclick={loadData}>Retry</Button>
      </CardContent>
    </Card>
  {:else}
    <Tabs.Root bind:value={activeTab} class="space-y-6">
      <Tabs.List variant="wrap">
        {#if !oidcConfigManaged}
          <Tabs.Trigger value="identity-providers">
            <Shield class="h-4 w-4" />
            Identity providers
            {#if oidcProviders.length > 0}
              <Badge variant="secondary" class="ml-1">{oidcProviders.length}</Badge>
            {/if}
          </Tabs.Trigger>
        {/if}
        <Tabs.Trigger value="integrations">
          <Bot class="h-4 w-4" />
          Integrations
        </Tabs.Trigger>
        <Tabs.Trigger value="jobs">
          <ListChecks class="h-4 w-4" />
          Jobs
        </Tabs.Trigger>
        <Tabs.Trigger value="usage-report">
          <Send class="h-4 w-4" />
          Usage report
        </Tabs.Trigger>
      </Tabs.List>

      <OidcProvidersTabContent
        message={oidcMessage.current}
        providers={oidcProviders}
        configManaged={oidcConfigManaged}
        loading={oidcLoading}
        error={oidcError}
        onAdd={openCreateProviderDialog}
        onEdit={openEditProviderDialog}
        onDelete={deleteProvider}
        onToggle={toggleProvider}
      />

      <IntegrationsTabContent
        platforms={platformSettings}
        onSave={handlePlatformSettingsSave}
        onDelete={handlePlatformSettingsDelete}
        {relay}
      />

      <JobsTabContent
        jobs={jobs?.rows ?? []}
        capped={jobs?.capped ?? false}
        loading={jobsLoading}
        error={jobsError}
        onRefresh={loadJobs}
      />

      <UsageReportTabContent
        status={usageReport}
        loading={usageReportLoading}
        error={usageReportError}
        onSetOptOut={setUsageTrackingOptOut}
        onRetry={loadUsageReport}
      />
    </Tabs.Root>
  {/if}

  <!-- OIDC Provider Create/Edit Dialog -->
  <OidcProviderDialog
    bind:open={isProviderDialogOpen}
    bind:editingProvider
    {roles}
    onSave={saveProvider}
    onCancel={() => {}}
  />
</div>

<ConfirmRequestDialog request={deletion} />
<ConfirmRequestDialog request={lockout} />
