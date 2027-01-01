<script lang="ts">
  import { dataTypeCount } from "#lib/utils/data-type-labels.svelte.js";
  import type { ConnectorDataSummary } from "@nocturne/api-client";
  import { deleteConfiguration } from "#lib/api/generated/configurations.generated.remote.js";
  import { deleteConnectorData } from "#lib/api/generated/services.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import DeleteRecordsConfirmDialog from "./DeleteRecordsConfirmDialog.svelte";
  import { toast } from "svelte-sonner";
  import { canChangeTenantSettings } from "#lib/authorization/tenant-settings.js";
  import { canSetUpConnectors } from "#lib/authorization/connector-setup.js";
  import { page } from "$app/state";
  import Database from "@lucide/svelte/icons/database";
  import Trash2 from "@lucide/svelte/icons/trash-2";

  interface Props {
    connectorId: string;
    displayName: string;
    hasExistingConfig: boolean;
    hasData: boolean | undefined;
    dataSummary: ConnectorDataSummary | null;
    onConfigDeleted?: () => void;
    onDataDeleted?: () => void;
  }

  const {
    connectorId,
    displayName,
    hasExistingConfig,
    hasData,
    dataSummary,
    onConfigDeleted,
    onDataDeleted,
  }: Props = $props();

  const canManage = $derived(
    canChangeTenantSettings(page.data.effectivePermissions, page.data.refusedAsDemoSubject)
  );
  const canSetUp = $derived(
    canSetUpConnectors(page.data.effectivePermissions, page.data.refusedAsDemoSubject)
  );

  let showDeleteConfigDialog = $state(false);
  let isDeletingConfig = $state(false);
  let deleteConfigError = $state<string | null>(null);

  let showDeleteDataDialog = $state(false);

  const recordCounts = $derived(
    Object.entries(dataSummary?.recordCounts ?? {}).filter(([, count]) => count > 0)
  );

  async function handleDeleteConfiguration() {
    isDeletingConfig = true;
    deleteConfigError = null;
    try {
      await deleteConfiguration(connectorId);
      showDeleteConfigDialog = false;
      toast.success(`Deleted the configuration of ${displayName}`);
      onConfigDeleted?.();
    } catch (e) {
      deleteConfigError = describeSubmitError(e, "Failed to delete configuration");
    } finally {
      isDeletingConfig = false;
    }
  }
</script>

{#if canSetUp && (hasExistingConfig || hasData)}
  <Separator class="my-6" />

  <Card variant="destructive" id="connector-danger-zone" class="scroll-mt-20">
    <CardHeader>
      <CardTitle variant="destructive">Danger zone</CardTitle>
      <CardDescription>Irreversible actions that affect this connector</CardDescription>
    </CardHeader>
    <CardContent class="@container space-y-4">
      {#if hasExistingConfig}
        <div class="flex flex-col gap-3 @lg:flex-row @lg:items-center @lg:justify-between">
          <div>
            <p class="font-medium">Delete configuration</p>
            <p class="text-sm text-muted-foreground">
              Remove this connector's configuration. The connector will need to be configured again
              to resume syncing.
            </p>
          </div>
          <Button
            class="shrink-0"
            variant="destructive"
            onclick={() => {
              deleteConfigError = null;
              showDeleteConfigDialog = true;
            }}
          >
            <Trash2 class="mr-2 h-4 w-4" />
            Delete config
          </Button>
        </div>
      {/if}

      {#if hasExistingConfig && hasData}
        <Separator />
      {/if}

      {#if hasData}
        <div class="flex flex-col gap-3 @lg:flex-row @lg:items-center @lg:justify-between">
          <div>
            <p class="font-medium">Delete synced data</p>
            <p class="text-sm text-muted-foreground">
              Permanently delete all data synced by this connector.
            </p>
            {#if !canManage}
              <p
                id="connector-delete-data-reason"
                class="text-sm text-muted-foreground"
                data-testid="connector-delete-data-reason"
              >
                Only members who can manage this site's settings can delete synced data.
              </p>
            {/if}
            {#if dataSummary}
              <div class="flex items-center gap-4 mt-2 text-xs text-muted-foreground flex-wrap">
                {#each Object.entries(dataSummary.recordCounts ?? {}) as [key, count], i (key)}
                  <span class="flex items-center gap-1">
                    {#if i === 0}<Database class="h-3 w-3" />{/if}
                    {dataTypeCount(key, count)}
                  </span>
                {/each}
              </div>
            {/if}
          </div>
          <Button
            class="shrink-0"
            variant="destructive"
            disabled={!hasData || !canManage}
            aria-describedby={canManage ? undefined : "connector-delete-data-reason"}
            onclick={() => (showDeleteDataDialog = true)}
          >
            <Trash2 class="mr-2 h-4 w-4" />
            Delete data
          </Button>
        </div>
      {/if}
    </CardContent>
  </Card>

  <ConfirmDialog
    bind:open={showDeleteConfigDialog}
    title="Delete {displayName} configuration"
    confirmLabel="Delete configuration"
    destructive
    busy={isDeletingConfig}
    onConfirm={handleDeleteConfiguration}
  >
    {#snippet description()}
      Nocturne permanently deletes all configuration and credentials for this connector. The
      connector stops syncing data. You cannot undo this action.
    {/snippet}

    {#if deleteConfigError}
      <p role="alert" class="text-sm text-destructive">{deleteConfigError}</p>
    {/if}
  </ConfirmDialog>

  <DeleteRecordsConfirmDialog
    bind:open={showDeleteDataDialog}
    name={displayName}
    {recordCounts}
    refusals={{
      sync_running:
        "A sync or a delete is in progress for this connector. Wait until it is complete, then try again.",
      import_running:
        "An import or a delete is in progress for this connector. Wait until it is complete, then try again.",
    }}
    onDelete={(allowReimport) => deleteConnectorData({ id: connectorId, allowReimport })}
    onDeleted={() => onDataDeleted?.()}
  >
    {#snippet description()}
      Nocturne deletes all the records that this connector imported from
      <strong>{displayName}</strong>. You cannot undo this action.
    {/snippet}
    {#snippet reimportNote(allowReimport)}
      {#if allowReimport}
        The connector stays enabled and imports this data again on its next sync, along with any of
        its records deleted earlier.
      {:else}
        The connector is disabled, and deleted records are never imported again, even if
        {displayName} still has them.
      {/if}
    {/snippet}
  </DeleteRecordsConfirmDialog>
{/if}
