<script lang="ts">
  import { syncReasonText } from "#lib/connectors/connector-sync-reason.svelte.js";
  import {
    ConnectionDirection,
    ConnectionKind,
    ConnectionStatus,
    ConnectorTimeZoneSource,
    OAuthClientIdentity,
    type Connection,
    type ConnectionCredential,
    type ConnectionStream,
    type ConnectorUnreadRecordsDto,
  } from "@nocturne/api-client";
  import { revoke as revokeAppGrant } from "#lib/api/generated/connectedApps.generated.remote.js";
  import {
    keep as keepDeviceCredential,
    revoke as revokeDirectGrant,
  } from "#lib/api/generated/directGrants.generated.remote.js";
  import { acceptOtherPerson } from "#lib/api/generated/configurations.generated.remote.js";
  import { deleteConnectionRecords } from "#lib/api/generated/services.generated.remote.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import BadgeCheck from "@lucide/svelte/icons/badge-check";
  import Ban from "@lucide/svelte/icons/ban";
  import Check from "@lucide/svelte/icons/check";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import CircleAlert from "@lucide/svelte/icons/circle-alert";
  import Clock from "@lucide/svelte/icons/clock";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import Info from "@lucide/svelte/icons/info";
  import ListOrdered from "@lucide/svelte/icons/list-ordered";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Wrench from "@lucide/svelte/icons/wrench";
  import X from "@lucide/svelte/icons/x";
  import { resolve } from "$app/paths";
  import { toast } from "svelte-sonner";
  import { getOAuthScopeDescription } from "#lib/constants/oauth-scopes.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import FormError from "#lib/forms/FormError.svelte";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import { dataTypeLabel } from "#lib/utils/data-type-labels.svelte.js";
  import { connectionStreamName } from "#lib/utils/data-source-display.svelte.js";
  import { formatMediumDate, formatNumber } from "#lib/utils/formatting.js";
  import { accessEndDate } from "#lib/components/members/access-end.js";
  import ConnectionLogo from "./ConnectionLogo.svelte";
  import { latestRecordsHref } from "./latest-records-href.js";
  import ConnectionStatusLabel from "./ConnectionStatusLabel.svelte";
  import ConnectionTime from "./ConnectionTime.svelte";
  import TypesNotPermittedNote from "./TypesNotPermittedNote.svelte";
  import DeleteRecordsConfirmDialog from "./DeleteRecordsConfirmDialog.svelte";
  import SyncRunningNote from "./SyncRunningNote.svelte";
  import UnreadRecordsNote from "./UnreadRecordsNote.svelte";
  import { plural } from "#lib/utils/plural.js";

  let {
    open = $bindable(false),
    connection,
    windowDays,
    activeWithinMinutes,
    canManage,
    canSetUp,
    syncing = false,
    quickSyncing = false,
    manualSyncRunning = false,
    supportsManualSync = true,
    signInRequired = false,
    unread,
    onQuickSync,
    onConnectorDetails,
    onDeleteStream,
  }: {
    open: boolean;
    connection: Connection | null;
    windowDays: number | undefined;
    /** Minutes without a record after which a connection that sends is no longer active. */
    activeWithinMinutes: number | undefined;
    /** Whether the viewer may delete the data of connectors and of their own credentials. */
    canManage: boolean;
    /** Whether the viewer may configure and sync connectors. */
    canSetUp: boolean;
    syncing?: boolean;
    quickSyncing?: boolean;
    /** Whether a manual sync of any connector is running. One runs at a time. */
    manualSyncRunning?: boolean;
    supportsManualSync?: boolean;
    /**
     * The session started from a sign-in link, and revoking access is the person's own sign-in's to
     * do.
     */
    signInRequired?: boolean;
    /** What the connector could not read, when it has such a note. */
    unread?: ConnectorUnreadRecordsDto;
    onQuickSync: (connectorId: string) => void;
    /** Opens the connector's health and date-range sync. Absent while its status is not loaded. */
    onConnectorDetails?: () => void;
    onDeleteStream: (stream: ConnectionStream) => void;
  } = $props();

  const WILDCARD_SCOPE = "*";

  const timeZoneNote = $derived.by(() => {
    switch (connection?.timeZone?.source) {
      case ConnectorTimeZoneSource.ConnectorZone:
        // @wc-include
        return "set on this connection";
      case ConnectorTimeZoneSource.ConnectorOffset:
        // @wc-include
        return "offset set on this connection";
      case ConnectorTimeZoneSource.TenantZone:
        // @wc-include
        return "from your Timezone setting";
      case ConnectorTimeZoneSource.TenantTimeline:
        // @wc-include
        return "from your Timezone history";
      case ConnectorTimeZoneSource.Utc:
        // @wc-include
        return "no time zone is set";
      default:
        return undefined;
    }
  });

  type CredentialWrite = "keep" | "revoke";
  let pendingWrite = $state<{ grantId: string; write: CredentialWrite } | null>(null);
  let writeError = $state<string | null>(null);

  const isConnector = $derived(connection?.kind === ConnectionKind.Connector);
  const streams = $derived(connection?.streams ?? []);
  const credentials = $derived(connection?.credentials ?? []);
  const recordCounts = $derived(Object.entries(connection?.recordCounts ?? {}));
  // The API gives the last use only of a credential the viewer sees in full, so "Never" is a claim
  // only about one of those.
  const knowsLastUse = $derived(credentials.some((c) => c.hasDetails === true));
  const canDeleteRecords = $derived(canManage && connection?.canDeleteRecords === true);

  let showDeleteRecords = $state(false);

  function canRevoke(credential: ConnectionCredential): boolean {
    return credential.canRevoke === true && !!credential.grantId;
  }

  function canKeep(credential: ConnectionCredential): boolean {
    return !!credential.stopsAt && credential.canKeep === true && !!credential.grantId;
  }

  function isPending(grantId: string, write: CredentialWrite): boolean {
    return pendingWrite?.grantId === grantId && pendingWrite.write === write;
  }

  async function runCredentialWrite(
    grantId: string,
    write: CredentialWrite,
    send: () => Promise<unknown>,
    done: string,
    failed: string
  ) {
    pendingWrite = { grantId, write };
    writeError = null;
    try {
      await send();
      toast.success(done);
    } catch (err) {
      confirmIdentity.askAfterRefusal(err);
      writeError = describeSubmitError(err, failed);
    } finally {
      pendingWrite = null;
    }
  }

  let acceptingPerson = $state(false);
  let acceptError = $state<string | null>(null);

  async function handleAcceptPerson(connectorId: string, personId: string) {
    acceptingPerson = true;
    acceptError = null;
    try {
      await acceptOtherPerson({ connectorName: connectorId, request: { personId } });
      onQuickSync(connectorId);
    } catch (err) {
      acceptError = describeSubmitError(err, "Failed to change the person. Try again.");
    } finally {
      acceptingPerson = false;
    }
  }

  function handleKeep(grantId: string) {
    return runCredentialWrite(
      grantId,
      "keep",
      () => keepDeviceCredential(grantId),
      "Connection kept.",
      "Failed to keep the connection. Try again."
    );
  }

  function handleRevoke(grantId: string) {
    return runCredentialWrite(
      grantId,
      "revoke",
      () =>
        connection?.kind === ConnectionKind.App
          ? revokeAppGrant(grantId)
          : revokeDirectGrant(grantId),
      "Access revoked.",
      "Failed to revoke access. Try again."
    );
  }
</script>

{#snippet disclosureChevron()}
  <ChevronDown
    class="size-4 transition-transform group-data-[state=open]:rotate-180"
    aria-hidden="true"
  />
{/snippet}

{#snippet typeCounts(counts: [string, number][])}
  {#each counts as [type, count], i (type)}
    {#if i > 0}
      <span aria-hidden="true">&nbsp;&middot;&nbsp;</span>
    {/if}
    <span class="whitespace-nowrap">
      {dataTypeLabel(type)}
      <span class="tabular-nums text-foreground">{formatNumber(count)}</span>
    </span>
  {/each}
{/snippet}

{#snippet permissions(scopes: string[])}
  {#if scopes.includes(WILDCARD_SCOPE)}
    <p class="flex items-center gap-1.5 text-sm font-medium text-warning">
      <AlertTriangle class="size-4 shrink-0" aria-hidden="true" />
      Full access
    </p>
  {:else if scopes.length > 0}
    <Collapsible.Root>
      <Collapsible.Trigger>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          <Button {...props} variant="subtle" size="inline" class="group">
            {plural(scopes.length, ["# permission", "# permissions"])}
            {@render disclosureChevron()}
          </Button>
        {/snippet}
      </Collapsible.Trigger>
      <Collapsible.Content>
        <ul class="mt-2 space-y-1.5">
          {#each scopes as scope (scope)}
            <li class="flex items-start gap-2 text-sm">
              <Check class="mt-0.5 size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
              <span class="text-muted-foreground">
                {getOAuthScopeDescription(scope)}
              </span>
            </li>
          {/each}
        </ul>
      </Collapsible.Content>
    </Collapsible.Root>
  {:else}
    <p class="text-sm text-muted-foreground">No permissions</p>
  {/if}
{/snippet}

<Dialog.Root bind:open onOpenChange={() => (writeError = acceptError = null)}>
  <Dialog.Content class="flex max-h-[85vh] max-w-lg flex-col">
    {#if connection}
      {@const name = connection.name ?? "API token"}
      <Dialog.Header>
        <Dialog.Title class="flex items-center gap-3">
          <ConnectionLogo {connection} />
          <span class="min-w-0 truncate">{name}</span>
          {#if connection.kind === ConnectionKind.App}
            {#if connection.identity === OAuthClientIdentity.Verified}
              <Badge variant="secondary" class="shrink-0">
                <BadgeCheck class="mr-1 h-3 w-3" />
                Verified
              </Badge>
            {:else if
              connection.identity === OAuthClientIdentity.Unverified ||
              connection.identity === OAuthClientIdentity.Claimed
            }
              <Badge variant="outline" class="shrink-0">Unverified</Badge>
            {:else}
              <Badge variant="outline" class="shrink-0">Self-registered</Badge>
            {/if}
          {/if}
        </Dialog.Title>
        <Dialog.Description>
          {#if connection.direction === ConnectionDirection.Sends}
            Sends to Nocturne
          {:else if connection.direction === ConnectionDirection.Fetches}
            Nocturne fetches
          {:else if connection.direction === ConnectionDirection.Imports}
            Imported from a file
          {:else}
            No records in the last {windowDays} days
          {/if}
        </Dialog.Description>
        <div class="flex flex-wrap items-center gap-x-4 gap-y-1 text-sm text-muted-foreground">
          <ConnectionStatusLabel status={connection.status} {syncing} />
          {#if connection.lastRecordAt}
            <ConnectionTime label="Last record" at={connection.lastRecordAt} />
          {:else if !isConnector}
            <ConnectionTime
              label="Last used"
              at={connection.lastUsedAt}
              fallback={knowsLastUse ? "Never" : undefined}
            />
          {/if}
          {#if connection.direction === ConnectionDirection.Fetches}
            <ConnectionTime label="Last sync" at={connection.lastSyncAt} fallback="Never" />
          {/if}
          {#if connection.lastPumpUploadAt}
            <ConnectionTime label="Last upload from the pump" at={connection.lastPumpUploadAt} />
          {/if}
          {#if connection.timeZone}
            <span>
              Time zone
              <span class="text-foreground">{connection.timeZone.id}</span>
              {#if timeZoneNote}({timeZoneNote}){/if}
            </span>
          {/if}
        </div>
        {#if
          connection.direction === ConnectionDirection.Sends &&
          connection.status === ConnectionStatus.Stopped
        }
          <p class="text-sm text-muted-foreground">
            No record arrived in the last {activeWithinMinutes} minutes. This connection sends
            glucose or device status all the time. It is possible that it stopped.
          </p>
        {:else if
          connection.direction === ConnectionDirection.Fetches &&
          connection.status === ConnectionStatus.Stopped
        }
          <p class="text-sm text-muted-foreground">
            The sync works, but the source sends no glucose readings. Make sure that sharing is on
            in the app for your sensor.
          </p>
        {:else if
          connection.direction === ConnectionDirection.Fetches &&
          connection.status === ConnectionStatus.Quiet
        }
          <p class="text-sm text-muted-foreground">
            This connector has no records from the last 24 hours.
          </p>
        {:else if
          connection.direction === ConnectionDirection.Sends &&
          connection.status === ConnectionStatus.Quiet
        }
          <p class="text-sm text-muted-foreground">
            No record arrived in the last {activeWithinMinutes} minutes. This connection sends only
            records that come from time to time, such as treatments. This is normal.
          </p>
        {/if}
        <TypesNotPermittedNote
          types={connection.typesNotPermitted}
          aapsSettings={connection.aapsSettingsNotPermitted}
          showSteps={canManage}
          class="text-sm text-muted-foreground"
        />
      </Dialog.Header>

      <div class="-mx-6 min-h-0 flex-1 space-y-6 overflow-y-auto px-6">
        {#if unread && connection.connectorId}
          <UnreadRecordsNote connectorId={connection.connectorId} {unread} canDismiss={canSetUp} />
        {/if}

        {#if connection.status === ConnectionStatus.Error || connection.clientUri}
          <div class="space-y-2">
            {#if connection.status === ConnectionStatus.Error}
              <p class="flex items-start gap-2 text-sm text-destructive">
                <CircleAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
                {syncReasonText(connection.errorReason, connection.sourceEnd, connection.errorRead)}
              </p>
              {#if canSetUp && connection.connectorId && connection.otherPerson?.id}
                {@const connectorId = connection.connectorId}
                {@const person = connection.otherPerson}
                <p class="text-sm">
                  The account now shows {person.name || person.id}. If this is the person whose data
                  you want, use their data. If not, correct the account, or set the person in the
                  connector settings.
                </p>
                <ConfirmDialog
                  title="Use the data of this person"
                  confirmLabel="Use this person"
                  onConfirm={() => handleAcceptPerson(connectorId, person.id!)}
                >
                  {#snippet trigger(props)}
                    <Button
                      {...props}
                      type="button"
                      variant="outline"
                      size="sm"
                      disabled={acceptingPerson}
                    >
                      {#if acceptingPerson}
                        <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
                      {/if}
                      Use this person
                    </Button>
                  {/snippet}
                  {#snippet description()}
                    Nocturne adds the data of {person.name || person.id} to the data it already
                    stored. If the stored data is of a different person, delete it first.
                  {/snippet}
                </ConfirmDialog>
                <FormError issues={acceptError} focusOnShow />
              {/if}
            {/if}
            {#if connection.clientUri}
              <a
                href={connection.clientUri}
                target="_blank"
                rel="external noopener noreferrer"
                class="inline-flex items-center gap-1 text-sm text-muted-foreground hover:underline"
              >
                {connection.clientUri}
                <ExternalLink class="size-3" aria-hidden="true" />
              </a>
            {/if}
          </div>
        {/if}

        {#if credentials.length > 0}
          <section class="space-y-2">
            <h3 class="text-sm font-semibold">Access</h3>

            {#if signInRequired && credentials.some((c) => canRevoke(c) || canKeep(c))}
              <SignInGate
                reason="Sign in again to change this access."
                onrequest={() => (open = false)}
              />
            {/if}

            {#if writeError}
              <div role="alert" class="flex items-start gap-2 text-sm text-destructive">
                <CircleAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
                <p class="flex-1">{writeError}</p>
                <Button
                  variant="ghost"
                  size="icon-sm"
                  class="shrink-0"
                  aria-label="Dismiss"
                  onclick={() => (writeError = null)}
                >
                  <X class="size-4" aria-hidden="true" />
                </Button>
              </div>
            {/if}

            <ul class="divide-y border-y">
              {#each credentials as credential (credential.grantId)}
                <li class="flex items-start gap-3 py-3">
                  <div class="min-w-0 flex-1 space-y-1">
                    <p class="flex flex-wrap items-center gap-x-3 text-sm font-medium">
                      <span class="truncate">
                        {#if credential.label}
                          {credential.label}
                        {:else}
                          No label
                        {/if}
                      </span>
                      {#if credential.isRevoked}
                        <span class="inline-flex items-center gap-1 text-muted-foreground">
                          <Ban class="size-3.5" aria-hidden="true" />
                          Revoked
                        </span>
                      {/if}
                      {#if credential.isMigrated}
                        <Badge variant="warning">Legacy: rotate to per-device key</Badge>
                      {/if}
                    </p>
                    {#if credential.hasDetails}
                      <p class="flex flex-wrap gap-x-4 gap-y-0.5 text-sm text-muted-foreground">
                        <ConnectionTime label="Created" at={credential.createdAt} />
                        <ConnectionTime
                          label="Last used"
                          at={credential.lastUsedAt}
                          fallback="Never"
                        />
                        {#if credential.limitTo24Hours}
                          <span class="flex items-center gap-1 text-warning">
                            <Clock class="h-3 w-3" aria-hidden="true" />
                            24-hour limit
                          </span>
                        {/if}
                      </p>
                      {@render permissions(credential.scopes ?? [])}
                    {/if}
                    {#if credential.isSiteToken}
                      <p class="text-sm text-muted-foreground">Belongs to this site</p>
                    {:else if !credential.hasDetails}
                      <p class="text-sm text-muted-foreground">Belongs to another member</p>
                    {/if}
                    {#if credential.stopsAt}
                      {@const stopDate = formatMediumDate(accessEndDate(credential.stopsAt))}
                      {@const maker = credential.setUpByName}
                      {#if credential.hasStopped}
                        <p
                          class="flex items-start gap-1.5 text-sm text-warning"
                          data-testid="credential-stop"
                        >
                          <CircleAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
                          <span>
                            {#if maker}
                              Stopped on {stopDate}. {maker} set it up.
                            {:else}
                              Stopped on {stopDate}.
                            {/if}
                          </span>
                        </p>
                      {:else}
                        <p
                          class="flex items-start gap-1.5 text-sm text-muted-foreground"
                          data-testid="credential-stop"
                        >
                          <Clock class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
                          <span>
                            {#if maker}
                              Stops on {stopDate}. {maker} set it up.
                            {:else}
                              Stops on {stopDate}.
                            {/if}
                          </span>
                        </p>
                      {/if}
                      {#if canKeep(credential)}
                        {@const grantId = credential.grantId!}
                        <Button
                          type="button"
                          variant="outline"
                          size="sm"
                          disabled={signInRequired || isPending(grantId, "keep")}
                          onclick={() => handleKeep(grantId)}
                        >
                          {#if isPending(grantId, "keep")}
                            <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
                          {/if}
                          Keep this connection
                        </Button>
                      {/if}
                    {/if}
                  </div>
                  {#if canRevoke(credential)}
                    {@const grantId = credential.grantId!}
                    <ConfirmDialog
                      title={
                        connection.kind === ConnectionKind.App
                          ? "Revoke access"
                          : "Revoke API token"
                      }
                      confirmLabel="Revoke"
                      destructive
                      onConfirm={() => handleRevoke(grantId)}
                    >
                      {#snippet trigger(props)}
                        <Button
                          {...props}
                          type="button"
                          variant="outline-destructive"
                          size="sm"
                          class="shrink-0"
                          disabled={signInRequired || isPending(grantId, "revoke")}
                        >
                          {#if isPending(grantId, "revoke")}
                            <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
                          {/if}
                          Revoke
                        </Button>
                      {/snippet}
                      {#snippet description()}
                        {#if connection.kind === ConnectionKind.App}
                          Revoke the access of {name} to your data? To give access again, authorize
                          the app again.
                          {#if (credential.deviceCount ?? 0) > 0}
                            {plural(credential.deviceCount ?? 0, [
                              "Nocturne also removes its # paired device, and the device stops receiving alerts.",
                              "Nocturne also removes its # paired devices, and they stop receiving alerts.",
                            ])}
                          {/if}
                        {:else}
                          Revoke "{credential.label ?? name}"? Apps that use this token lose access
                          immediately.
                        {/if}
                      {/snippet}
                    </ConfirmDialog>
                  {/if}
                </li>
              {/each}
            </ul>
          </section>
        {/if}

        {#if connection.id}
          <Button
            variant="outline"
            size="sm"
            href={latestRecordsHref(connection.id)}
            onclick={() => (open = false)}
          >
            <ListOrdered class="size-4" aria-hidden="true" />
            Latest records
          </Button>
        {/if}

        {#if connection.direction !== ConnectionDirection.NoRecords}
          <section class="space-y-2">
            <h3 class="text-sm font-semibold">Records in the last {windowDays} days</h3>
            {#if recordCounts.length === 0}
              <p class="text-sm text-muted-foreground">No records</p>
            {:else}
              <p class="text-sm text-muted-foreground">
                {@render typeCounts(recordCounts)}
              </p>
            {/if}

            {#if streams.length > 0}
              <Collapsible.Root>
                <Collapsible.Trigger>
                  {#snippet child({ props }: { props: Record<string, unknown> })}
                    <Button {...props} variant="subtle" size="inline" class="group">
                      Records by device name
                      {@render disclosureChevron()}
                    </Button>
                  {/snippet}
                </Collapsible.Trigger>
                <Collapsible.Content>
                  <ul class="mt-2 divide-y border-y">
                    {#each
                      streams as stream (`${stream.key}|${stream.dataSource ?? ""}|${stream.device ?? ""}`)
                    }
                      {@const streamName = connectionStreamName(stream)}
                      <li class="flex items-start gap-3 py-3">
                        <div class="min-w-0 flex-1 space-y-0.5">
                          <p class="truncate text-sm font-medium">{streamName}</p>
                          <p class="text-sm text-muted-foreground">
                            {@render typeCounts(Object.entries(stream.recordCounts ?? {}))}
                          </p>
                          <p class="text-sm text-muted-foreground">
                            <ConnectionTime label="Last record" at={stream.lastRecordAt} />
                          </p>
                        </div>
                        {#if canManage && stream.canDelete}
                          <Button
                            variant="ghost-destructive"
                            size="icon"
                            class="shrink-0"
                            aria-label={`Delete data from ${streamName}`}
                            onclick={() => onDeleteStream(stream)}
                          >
                            <Trash2 class="size-4" aria-hidden="true" />
                          </Button>
                        {/if}
                      </li>
                    {/each}
                  </ul>
                </Collapsible.Content>
              </Collapsible.Root>
            {/if}
          </section>
        {/if}

        {#if canSetUp && !canManage && connection?.canDeleteRecords === true}
          <p class="text-sm text-muted-foreground" data-testid="connection-delete-reason">
            Only members who can manage this site's settings can delete synced data.
          </p>
        {/if}

        {#if canDeleteRecords}
          <Button
            variant="outline-destructive"
            size="sm"
            onclick={() => (showDeleteRecords = true)}
          >
            <Trash2 class="size-4" aria-hidden="true" />
            Delete data...
          </Button>
        {/if}

        {#if isConnector && connection.connectorId && (canSetUp || onConnectorDetails)}
          {@const connectorId = connection.connectorId}
          <div class="flex flex-wrap gap-2">
            {#if canSetUp}
              <Button
                variant="outline"
                size="sm"
                href={resolve(`settings/connectors/${connectorId.toLowerCase()}`)}
              >
                <Wrench class="size-4" aria-hidden="true" />
                Configure
              </Button>
            {/if}
            {#if
              canSetUp &&
              supportsManualSync &&
              connection.direction === ConnectionDirection.Fetches &&
              connection.status !== ConnectionStatus.Disabled
            }
              <Button
                variant="outline"
                size="sm"
                disabled={quickSyncing || syncing || manualSyncRunning}
                onclick={() => onQuickSync(connectorId)}
              >
                {#if quickSyncing || syncing}
                  <Loader2 class="size-4 animate-spin" aria-hidden="true" />
                {:else}
                  <RefreshCw class="size-4" aria-hidden="true" />
                {/if}
                Sync now
              </Button>
              {#if manualSyncRunning && !quickSyncing && !syncing}
                <SyncRunningNote />
              {/if}
            {/if}
            {#if onConnectorDetails}
              <Button variant="outline" size="sm" onclick={onConnectorDetails}>
                <Info class="size-4" aria-hidden="true" />
                Connector details
              </Button>
            {/if}
          </div>
        {/if}
      </div>

      <Dialog.Footer>
        <Button variant="outline" onclick={() => (open = false)}>Close</Button>
      </Dialog.Footer>
    {/if}
  </Dialog.Content>
</Dialog.Root>

{#if canDeleteRecords && connection}
  {@const grantIds = credentials.flatMap((c) => (c.grantId ? [c.grantId] : []))}
  <DeleteRecordsConfirmDialog
    bind:open={showDeleteRecords}
    name={connection.name ?? "API token"}
    {recordCounts}
    {windowDays}
    notFound={{
      title: "You cannot delete this data",
      message: "A credential of this connection is not yours, or it was removed.",
    }}
    onDelete={(allowReimport) => deleteConnectionRecords({ grantIds, allowReimport })}
  />
{/if}
