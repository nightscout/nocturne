<script lang="ts">
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import ScrollText from "@lucide/svelte/icons/scroll-text";
  import History from "@lucide/svelte/icons/history";
  import SettingsLinkCard from "#lib/components/settings/SettingsLinkCard.svelte";
  import Settings2 from "@lucide/svelte/icons/settings-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import X from "@lucide/svelte/icons/x";
  import { EmptyState } from "#lib/components/shared/index.js";
  import {
    getMutationAuditLog,
    getReadAccessAuditLog,
    getAuditConfig,
    updateAuditConfig,
  } from "#lib/api/generated/audits.generated.remote.js";
  import AuditMutationsTable from "#lib/components/audit/AuditMutationsTable.svelte";
  import AuditReadsTable from "#lib/components/audit/AuditReadsTable.svelte";
  import { localDayStart, localDayEnd } from "#lib/utils/timezone.js";
  import { toIsoString } from "#lib/utils/api-date.js";
  import { plural } from "#lib/utils/plural.js";

  // Permissions
  const canManageAudit = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "audit.manage"),
  );

  const canViewMemberHistory = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "members.manage"),
  );

  // --- Config ---
  const configQuery = getAuditConfig();
  const config = $derived(configQuery.current);

  let readAuditEnabled = $state(false);
  let readRetentionDays = $state("");
  let mutationRetentionDays = $state("");
  let isSaving = $state(false);
  let configLoaded = $state(false);

  $effect(() => {
    if (config && !configLoaded) {
      readAuditEnabled = config.readAuditEnabled ?? false;
      readRetentionDays = config.readAuditRetentionDays?.toString() ?? "";
      mutationRetentionDays = config.mutationAuditRetentionDays?.toString() ?? "";
      configLoaded = true;
    }
  });

  async function saveConfig() {
    isSaving = true;
    try {
      await updateAuditConfig({
        readAuditEnabled,
        readAuditRetentionDays: readRetentionDays ? parseInt(readRetentionDays) : null,
        mutationAuditRetentionDays: mutationRetentionDays ? parseInt(mutationRetentionDays) : null,
      });
      configLoaded = false;
    } finally {
      isSaving = false;
    }
  }

  async function enableReadAudit() {
    isSaving = true;
    try {
      await updateAuditConfig({
        readAuditEnabled: true,
        readAuditRetentionDays: config?.readAuditRetentionDays ?? null,
        mutationAuditRetentionDays: config?.mutationAuditRetentionDays ?? null,
      });
      readAuditEnabled = true;
      configLoaded = false;
    } finally {
      isSaving = false;
    }
  }

  // --- Tab state ---
  let activeTab = $state("mutations");

  /**
   * The log is fetched a page at a time while the tab badge shows the server's
   * total, so without this the table quietly ends at the page limit and looks
   * like the whole range.
   */
  const ROW_LIMIT = 500;

  // --- Mutation log server-side filters ---
  const defaultFrom = new Date(Date.now() - 7 * 24 * 60 * 60 * 1000).toISOString().split("T")[0];
  const defaultTo = new Date().toISOString().split("T")[0];

  let mFrom = $state(defaultFrom);
  let mTo = $state(defaultTo);
  let mGlobalFilter = $state("");

  // A cleared date input names no instant; "" fails the query's validation, as
  // an Invalid Date did, rather than throwing from toISOString inside the derived.
  const mutationsQuery = $derived(
    getMutationAuditLog({
      from: toIsoString(localDayStart(mFrom)) ?? "",
      to: toIsoString(localDayEnd(mTo)) ?? "",
      limit: ROW_LIMIT,
      offset: 0,
      sort: "created_at_desc",
    }),
  );
  const mutationsResult = $derived(mutationsQuery.current);
  const mutations = $derived(mutationsResult?.data ?? []);
  const mutationsTotal = $derived(mutationsResult?.pagination?.total ?? 0);

  // --- Read access log server-side filters ---
  let rFrom = $state(defaultFrom);
  let rTo = $state(defaultTo);
  let rGlobalFilter = $state("");

  const readsQuery = $derived(
    getReadAccessAuditLog({
      from: toIsoString(localDayStart(rFrom)) ?? "",
      to: toIsoString(localDayEnd(rTo)) ?? "",
      limit: ROW_LIMIT,
      offset: 0,
      sort: "created_at_desc",
    }),
  );
  const readsResult = $derived(readsQuery.current);
  const reads = $derived(readsResult?.data ?? []);
  const readsTotal = $derived(readsResult?.pagination?.total ?? 0);

  // --- Filter state helpers ---
  const mHasDateFilter = $derived(
    mFrom !== defaultFrom || mTo !== defaultTo
  );

  const rHasDateFilter = $derived(
    rFrom !== defaultFrom || rTo !== defaultTo
  );

  function resetMutationDateFilter() {
    mFrom = new Date(Date.now() - 7 * 24 * 60 * 60 * 1000).toISOString().split("T")[0];
    mTo = new Date().toISOString().split("T")[0];
  }

  function resetReadDateFilter() {
    rFrom = new Date(Date.now() - 7 * 24 * 60 * 60 * 1000).toISOString().split("T")[0];
    rTo = new Date().toISOString().split("T")[0];
  }
</script>

<svelte:head>
  <title>Audit log - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl p-3 @md:p-6 space-y-6">
  <div class="flex items-center gap-3">
    <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <ScrollText class="h-6 w-6 text-primary" />
    </div>
    <div>
      <h1 class="text-2xl font-bold tracking-tight">Audit log</h1>
      <p class="text-muted-foreground">
        View data changes and access history for compliance
      </p>
    </div>
  </div>

  {#if canViewMemberHistory}
    <SettingsLinkCard
      link={{
        title: "Member history",
        description: "Review who gave or took access to your data, and when.",
        href: "/settings/members/history",
        icon: History,
      }}
    />
  {/if}

  <!-- Config Card (audit.manage only) -->
  {#if canManageAudit}
    <Card.Root>
      <Card.Header>
        <Card.Title class="flex items-center gap-2">
          <Settings2 class="h-4 w-4" />
          Audit configuration
        </Card.Title>
      </Card.Header>
      <Card.Content>
        <div class="grid gap-4 @sm:grid-cols-3">
          <div class="flex items-center gap-3">
            <Switch
              checked={readAuditEnabled}
              onCheckedChange={(v: boolean) => (readAuditEnabled = v === true)}
            />
            <Label>Read access logging</Label>
          </div>
          <div class="space-y-1">
            <Label for="read-retention">Read log retention (days)</Label>
            <Input
              id="read-retention"
              type="number"
              min="1"
              placeholder="Platform default"
              bind:value={readRetentionDays}
            />
          </div>
          <div class="space-y-1">
            <Label for="mutation-retention">Mutation log retention (days)</Label>
            <Input
              id="mutation-retention"
              type="number"
              min="1"
              placeholder="Platform default"
              bind:value={mutationRetentionDays}
            />
          </div>
        </div>
      </Card.Content>
      <Card.Footer>
        <Button onclick={saveConfig} disabled={isSaving}>
          {#if isSaving}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
          {/if}
          Save configuration
        </Button>
      </Card.Footer>
    </Card.Root>
  {/if}

  <!-- Tabbed Log Viewer -->
  <Tabs.Root bind:value={activeTab} class="space-y-4">
    <Tabs.List variant="wrap">
      <Tabs.Trigger value="mutations">
        Data changes
        {#if mutationsTotal > 0}
          <Badge variant="secondary" class="ml-2">{mutationsTotal}</Badge>
        {/if}
      </Tabs.Trigger>
      <Tabs.Trigger value="reads">
        Data access
        {#if readsTotal > 0}
          <Badge variant="secondary" class="ml-2">{readsTotal}</Badge>
        {/if}
      </Tabs.Trigger>
    </Tabs.List>

    <!-- === Mutation Audit Log Tab === -->
    <Tabs.Content value="mutations" class="space-y-4">
      <!-- Date Range Filter Card -->
      <Card.Root>
        <Card.Content class="p-4">
          <div class="flex flex-col gap-4 @lg:flex-row @lg:items-end @lg:justify-between">
            <div class="flex flex-1 flex-col gap-4 @lg:flex-row @lg:items-end">
              <div class="space-y-1">
                <Label for="m-from">From</Label>
                <Input id="m-from" type="date" bind:value={mFrom} />
              </div>
              <div class="space-y-1">
                <Label for="m-to">To</Label>
                <Input id="m-to" type="date" bind:value={mTo} />
              </div>
            </div>

            <div class="flex items-center gap-2">
              {#if mHasDateFilter}
                <Button variant="ghost" size="sm" onclick={resetMutationDateFilter}>
                  <X class="mr-1 h-4 w-4" />
                  Reset dates
                </Button>
              {/if}
            </div>
          </div>

          {#if mHasDateFilter}
            <div class="mt-4 flex flex-wrap items-center gap-2 pt-4 border-t text-sm">
              <span class="text-muted-foreground">Date range:</span>
              <Badge
                variant="outline"
                onremove={resetMutationDateFilter}
                removeLabel="Clear date range"
              >
                {mFrom} to {mTo}
              </Badge>
            </div>
          {/if}
        </Card.Content>
      </Card.Root>

      <!-- Mutations Smart Table -->
      <Card.Root>
        <Card.Content class="p-0">
          <AuditMutationsTable
            rows={mutations}
            bind:globalFilter={mGlobalFilter}
          />
        </Card.Content>
        {#if mutationsTotal > mutations.length}
          <Card.Footer variant="muted" class="border-t pt-4">
            Showing the {mutations.length} most recent of {plural(mutationsTotal, [
              "# entry",
              "# entries",
            ])} in
            this range. Narrow the dates to see the rest.
          </Card.Footer>
        {/if}
      </Card.Root>
    </Tabs.Content>

    <!-- === Read Access Log Tab === -->
    <Tabs.Content value="reads" class="space-y-4">
      <!-- Gated on the saved config, not the switch: flipping the switch without
           saving would otherwise reveal an empty table the server isn't filling. -->
      {#if !config?.readAuditEnabled}
        <EmptyState
          art="clock"
          variant="card"
          title="Read audit is not enabled"
          body={canManageAudit
            ? "Enable read access logging to track who views patient data."
            : "Contact your admin to enable read audit logging."}
          action={canManageAudit ? enableReadAuditAction : undefined}
        />
        {#snippet enableReadAuditAction()}
          <Button onclick={enableReadAudit} disabled={isSaving}>
            {#if isSaving}
              <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            {/if}
            Enable now
          </Button>
        {/snippet}
      {:else}
        <!-- Date Range Filter Card -->
        <Card.Root>
          <Card.Content class="p-4">
            <div class="flex flex-col gap-4 @lg:flex-row @lg:items-end @lg:justify-between">
              <div class="flex flex-1 flex-col gap-4 @lg:flex-row @lg:items-end">
                <div class="space-y-1">
                  <Label for="r-from">From</Label>
                  <Input id="r-from" type="date" bind:value={rFrom} />
                </div>
                <div class="space-y-1">
                  <Label for="r-to">To</Label>
                  <Input id="r-to" type="date" bind:value={rTo} />
                </div>
              </div>

              <div class="flex items-center gap-2">
                {#if rHasDateFilter}
                  <Button variant="ghost" size="sm" onclick={resetReadDateFilter}>
                    <X class="mr-1 h-4 w-4" />
                    Reset dates
                  </Button>
                {/if}
              </div>
            </div>

            {#if rHasDateFilter}
              <div class="mt-4 flex flex-wrap items-center gap-2 pt-4 border-t text-sm">
                <span class="text-muted-foreground">Date range:</span>
                <Badge
                  variant="outline"
                  onremove={resetReadDateFilter}
                  removeLabel="Clear date range"
                >
                  {rFrom} to {rTo}
                </Badge>
              </div>
            {/if}
          </Card.Content>
        </Card.Root>

        <!-- Reads Smart Table -->
        <Card.Root>
          <Card.Content class="p-0">
            <AuditReadsTable
              rows={reads}
              bind:globalFilter={rGlobalFilter}
            />
          </Card.Content>
          {#if readsTotal > reads.length}
            <Card.Footer variant="muted" class="border-t pt-4">
              Showing the {reads.length} most recent of {plural(readsTotal, [
                "# entry",
                "# entries",
              ])} in this
              range. Narrow the dates to see the rest.
            </Card.Footer>
          {/if}
        </Card.Root>
      {/if}
    </Tabs.Content>
  </Tabs.Root>
</div>
