<script lang="ts">
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import { getLatestRecords } from "#lib/api/generated/services.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import StoredValues from "#lib/components/connectors/StoredValues.svelte";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import SettingsPageSkeleton from "#lib/components/settings/SettingsPageSkeleton.svelte";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import {
    hiddenReasonText,
    latestRecordSummary,
    latestRecordTypeLabel,
  } from "#lib/connectors/latest-records.svelte.js";
  import { dataSourceKindLabel } from "#lib/utils/data-source-display.svelte.js";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import CircleAlert from "@lucide/svelte/icons/circle-alert";
  import EyeOff from "@lucide/svelte/icons/eye-off";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";

  const handedOff = $derived(isHandedOffSession());
  const source = $derived(page.url.searchParams.get("source"));
  const query = $derived(source && !handedOff ? getLatestRecords({ source }) : null);
  const latest = $derived(query?.current ?? null);
  const loadError = $derived.by(() => {
    if (query?.error == null) return null;
    return query.error.status === 404
      ? "Could not find this connection. It is possible that it was removed."
      : remoteErrorMessage(query.error, "Could not load the latest records.");
  });
  const sourceName = $derived(
    latest?.kind ? dataSourceKindLabel(latest.kind) : (latest?.name ?? "API token")
  );

  const nothingArrived = $derived((latest?.types ?? []).length === 0);

  let refreshing = $state(false);
  async function refresh() {
    refreshing = true;
    try {
      await query?.refresh();
    } catch {
      // `query.error` carries the failure to the page.
    } finally {
      refreshing = false;
    }
  }
</script>

<svelte:head>
  <title>Latest records - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl space-y-6 p-3 @md:p-6">
  <a
    href={resolve("settings/connectors")}
    class="inline-flex items-center gap-1 text-sm text-muted-foreground hover:text-foreground"
  >
    <ArrowLeft class="size-4" aria-hidden="true" />
    Connectors & apps
  </a>

  <div class="flex flex-wrap items-start justify-between gap-3">
    <div class="min-w-0 space-y-1">
      <h1 class="text-2xl font-bold tracking-tight">Latest records</h1>
      {#if latest}
        <p class="truncate font-medium">{sourceName}</p>
        {#if latest.reportedAs && latest.reportedAs !== sourceName}
          <p class="truncate text-sm text-muted-foreground">{latest.reportedAs}</p>
        {/if}
        <p class="max-w-prose text-sm text-muted-foreground">
          The last {latest.limitPerType} records of each type that arrived in the last
          {latest.windowDays} days. The record that arrived last is first. These are the values that
          Nocturne stored, not the original upload. This page does not include sleep, food, or
          profile settings.
        </p>
      {/if}
    </div>
    {#if query}
      <Button variant="outline" size="sm" onclick={refresh} disabled={refreshing}>
        <RefreshCw class="size-4 {refreshing ? 'animate-spin' : ''}" aria-hidden="true" />
        Refresh
      </Button>
    {/if}
  </div>

  {#if handedOff}
    <SignInGate reason="Sign in again to see the latest records of a connection." />
  {:else if !source}
    <EmptyState
      art="plug"
      title="No connection selected"
      body="Open a connection in Connectors & apps, then select Latest records."
    />
  {:else}
    {#if loadError}
      <Card.Root variant="destructive" size="sm">
        <div role="alert" class="flex flex-wrap items-center gap-3">
          <CircleAlert class="size-5 shrink-0 text-destructive" aria-hidden="true" />
          <p class="min-w-0 flex-1 text-sm font-medium">{loadError}</p>
        </div>
      </Card.Root>
    {/if}

    {#if latest}
      {#if latest.rejectedUploads || (latest.rejectedUploads === 0 && nothingArrived)}
        <Card.Root size="sm">
          <div class="flex flex-wrap items-center gap-3">
            {#if latest.rejectedUploads}
              <CircleAlert class="size-5 shrink-0 text-warning" aria-hidden="true" />
            {/if}
            <p class="min-w-0 flex-1 text-sm">
              {#if latest.rejectedUploads}
                {plural(latest.rejectedUploads, [
                  "The rejected uploads have # entry with the name of this source.",
                  "The rejected uploads have # entries with the name of this source.",
                ])}
                Nocturne did not store these records.
              {:else}
                No rejected upload has the name of this source. If the app sends data, make sure
                that its records are not there under a different name.
              {/if}
            </p>
            <Button
              variant="outline"
              size="sm"
              href={resolve("reports/data-quality/rejected-uploads")}
            >
              Rejected uploads
            </Button>
          </div>
        </Card.Root>
      {/if}

      {#if latest.typesWithheld}
        <p class="text-sm text-muted-foreground">
          Your access does not include all types of records. This page does not show the other
          types.
        </p>
      {/if}
      {#if latest.limitedTo24Hours}
        <p class="text-sm text-muted-foreground">
          Your access includes only records with a time in the last 24 hours.
        </p>
      {/if}

      {#each latest.types ?? [] as list (list.type)}
        {@const type = list.type!}
        <Card.Root>
          <Card.Header>
            <h2 class="font-semibold leading-none">{latestRecordTypeLabel(type)}</h2>
          </Card.Header>
          <Card.Content>
            <Table.Root>
              <Table.Header>
                <Table.Row>
                  <Table.Head>Arrived</Table.Head>
                  <Table.Head>Time of the record</Table.Head>
                  <Table.Head>Record</Table.Head>
                </Table.Row>
              </Table.Header>
              <Table.Body>
                {#each list.records ?? [] as record (record.id)}
                  {@const summary = latestRecordSummary(type, record)}
                  <Table.Row class="align-top">
                    <Table.Cell class="whitespace-nowrap tabular-nums">
                      {formatMediumDateTime(record.receivedMills)}
                    </Table.Cell>
                    <Table.Cell class="whitespace-nowrap tabular-nums">
                      {formatMediumDateTime(record.mills)}
                    </Table.Cell>
                    <Table.Cell class="w-full space-y-1 whitespace-normal">
                      {#if summary}
                        <p class="wrap-anywhere">{summary}</p>
                      {/if}
                      {#if record.hiddenBy}
                        <p class="flex items-start gap-1.5 text-sm text-muted-foreground">
                          <EyeOff class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
                          {hiddenReasonText(record.hiddenBy)}
                        </p>
                      {/if}
                      <StoredValues record={record.record} />
                    </Table.Cell>
                  </Table.Row>
                {/each}
              </Table.Body>
            </Table.Root>
          </Card.Content>
        </Card.Root>
      {:else}
        <EmptyState
          art="plug"
          title="No records"
          body="No record from this source arrived in this time. An app that only reads data sends no records."
        />
      {/each}
    {:else if !loadError}
      <SettingsPageSkeleton cardCount={3} />
    {/if}
  {/if}
</div>
