<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import {
    deleteCustomReport,
    getCustomReports,
  } from "#lib/api/generated/customReports.generated.remote.js";
  import type { CustomReportSummary } from "@nocturne/api-client";
  import {
    clearDraft,
    draftOwner,
    dropExpiredDrafts,
  } from "#lib/components/reports/custom/workspace/report-draft.svelte.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import { formatMediumDateTime, formatNumber } from "#lib/utils/formatting.js";
  import LayoutDashboard from "@lucide/svelte/icons/layout-dashboard";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import { toast } from "svelte-sonner";
  import { onMount } from "svelte";

  const resource = contextResource(() => getCustomReports(), {
    errorTitle: "Could not load the custom reports",
  });

  const reports = $derived<CustomReportSummary[]>(resource.current ?? []);

  onMount(() => dropExpiredDrafts());
  const clamped = $derived(page.data.limitTo24Hours === true);
  const handedOff = $derived(isHandedOffSession());

  let pendingDelete = $state<CustomReportSummary | null>(null);
  let deleting = $state(false);
  let deleteError = $state<string | null>(null);

  async function confirmDelete() {
    if (!pendingDelete?.id) return;
    deleting = true;
    deleteError = null;
    try {
      await deleteCustomReport(pendingDelete.id);
      clearDraft(draftOwner(page.data), pendingDelete.id);
      pendingDelete = null;
      toast.success("Nocturne deleted the report.");
    } catch (err) {
      confirmIdentity.askAfterRefusal(err);
      deleteError = describeSubmitError(err, "Could not delete the report. Try again.");
    } finally {
      deleting = false;
    }
  }
</script>

<div class="@container space-y-6">
  <div class="flex flex-wrap items-start gap-3">
    <div class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg bg-primary/10">
      <LayoutDashboard class="h-5 w-5 text-primary" aria-hidden="true" />
    </div>
    <div class="space-y-1">
      <h2 class="text-xl font-semibold">Saved custom reports</h2>
      <p class="text-sm text-muted-foreground">
        A custom report shows the charts and figures of your data that you select. Each member of
        this account sees the same list.
      </p>
    </div>
    {#if !clamped && !handedOff}
      <Button class="@lg:ml-auto" href={resolve("/(authenticated)/reports/custom/new")}>
        <Plus aria-hidden="true" />
        New report
      </Button>
    {/if}
  </div>
  {#if clamped}
    <p class="text-sm text-muted-foreground" role="status" data-testid="clamped-note">
      Your access is limited to the last 24 hours. It cannot create reports.
    </p>
  {:else if handedOff}
    <SignInGate reason="Sign in again to make, change, or delete a report." />
  {/if}

  {#if deleteError}
    <p class="text-sm text-destructive" role="alert">{deleteError}</p>
  {/if}

  {#if resource.current}
    {#if reports.length === 0}
      <p class="text-sm text-muted-foreground">
        No custom reports.
        {#if !clamped && !handedOff}To make a report, select New report.{/if}
      </p>
    {:else}
      <Table.Root>
        <Table.Header>
          <Table.Row>
            <Table.Head>Name</Table.Head>
            <Table.Head>Last changed</Table.Head>
            <Table.Head>Blocks</Table.Head>
            <Table.Head><span class="sr-only">Actions</span></Table.Head>
          </Table.Row>
        </Table.Header>
        <Table.Body>
          {#each reports as report (report.id)}
            <Table.Row>
              <Table.Cell class="font-medium">
                <a href={resolve(`reports/custom/${report.id}`)} class="hover:underline"
                  >{report.name}</a
                >
              </Table.Cell>
              <Table.Cell class="whitespace-nowrap tabular-nums"
                >{formatMediumDateTime(report.updatedAt)}</Table.Cell
              >
              <Table.Cell class="tabular-nums">{formatNumber(report.panelCount ?? 0)}</Table.Cell>
              <Table.Cell class="text-right">
                {#if report.canEdit && !handedOff}
                  <Button
                    variant="ghost"
                    size="sm"
                    aria-label="Delete {report.name}"
                    onclick={() => (pendingDelete = report)}
                  >
                    <Trash2 class="size-4" aria-hidden="true" />
                    Delete
                  </Button>
                {/if}
              </Table.Cell>
            </Table.Row>
          {/each}
        </Table.Body>
      </Table.Root>
    {/if}
  {/if}
</div>

<ConfirmDialog
  open={pendingDelete !== null}
  onOpenChange={(open) => {
    if (!open) pendingDelete = null;
  }}
  title="Delete this custom report?"
  confirmLabel="Delete"
  destructive
  busy={deleting}
  onConfirm={confirmDelete}
>
  {#snippet description()}
    Nocturne will delete "{pendingDelete?.name}" for every member of this account. Your data stays.
  {/snippet}
</ConfirmDialog>
