<script module lang="ts">
  /** The DOM id of a connection's row, for a caller that moves focus to it. */
  export function connectionRowId(connectionId: string): string {
    return `connection-${connectionId}`;
  }
</script>

<script lang="ts">
  import { syncReasonText } from "#lib/connectors/connector-sync-reason.svelte.js";
  import {
    ConnectionDirection,
    ConnectionKind,
    ConnectionStatus,
    type Connection,
    type ConnectorUnreadRecordsDto,
  } from "@nocturne/api-client";
  import { Item } from "#lib/components/ui/item/index.js";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import { formatNumber } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import ConnectionLogo from "./ConnectionLogo.svelte";
  import ConnectionStatusLabel from "./ConnectionStatusLabel.svelte";
  import ConnectionTime from "./ConnectionTime.svelte";
  import TypesNotPermittedNote from "./TypesNotPermittedNote.svelte";

  let {
    connection,
    windowDays,
    syncing = false,
    unread,
    onclick,
  }: {
    connection: Connection;
    windowDays: number | undefined;
    syncing?: boolean;
    /** What the connector could not read, when it has such a note. */
    unread?: ConnectorUnreadRecordsDto;
    onclick: () => void;
  } = $props();

  const isConnector = $derived(connection.kind === ConnectionKind.Connector);
  // The API gives the last use only of a credential the viewer sees in full, so "Never" is a claim
  // only about one of those.
  const knowsLastUse = $derived((connection.credentials ?? []).some((c) => c.hasDetails === true));
</script>

<li>
  <Item variant="row" id={connection.id ? connectionRowId(connection.id) : undefined} {onclick}>
    <ConnectionLogo {connection} />

    <span class="min-w-0 flex-1 space-y-0.5">
      <span class="block truncate font-medium">
        {#if connection.name}
          {connection.name}
        {:else}
          API token
        {/if}
      </span>

      <span class="block text-sm text-muted-foreground">
        {#if connection.direction === ConnectionDirection.Sends}
          Sends to Nocturne
        {:else if connection.direction === ConnectionDirection.Fetches}
          Nocturne fetches
        {:else if connection.direction === ConnectionDirection.Imports}
          Imported from a file
        {:else}
          No records in the last {windowDays} days
        {/if}
        {#if (connection.totalRecords ?? 0) > 0}
          <span aria-hidden="true">&middot;</span>
          {formatNumber(connection.totalRecords)} records in the last {windowDays} days
        {/if}
      </span>

      <span class="flex flex-wrap gap-x-4 gap-y-0.5 text-sm text-muted-foreground">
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
      </span>

      {#if connection.status === ConnectionStatus.Error}
        <span class="block text-sm text-destructive">
          {syncReasonText(connection.errorReason, connection.sourceEnd, connection.errorRead)}
        </span>
      {/if}
      {#if unread}
        <span class="block text-sm text-warning">
          {#if (unread.doses ?? 0) > 0}
            {plural(unread.doses ?? 0, [
              "Nocturne could not read # dose.",
              "Nocturne could not read # doses.",
            ])}
          {:else if (unread.basalPrograms ?? []).length > 0}
            Nocturne could not read a basal program.
          {:else}
            Nocturne could not read some records.
          {/if}
        </span>
      {/if}
      <TypesNotPermittedNote
        types={connection.typesNotPermitted}
        aapsSettings={connection.aapsSettingsNotPermitted}
        class="text-sm text-muted-foreground"
      />
    </span>

    <span class="max-w-1/3 shrink-0">
      <ConnectionStatusLabel status={connection.status} {syncing} />
    </span>

    <ChevronRight class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
  </Item>
</li>
