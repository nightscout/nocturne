<script lang="ts">
  import { formatNumber, onePlacePercent } from "#lib/utils/formatting.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { toast } from "svelte-sonner";
  import Link2 from "@lucide/svelte/icons/link-2";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import CheckCircle from "@lucide/svelte/icons/circle-check-big";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import {
    startDeduplicationJob,
    getJobStatus as getDeduplicationJobStatus,
    getCurrentJobStatus,
    cancelJob as cancelDeduplicationJob,
  } from "#lib/api/generated/deduplications.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { DeduplicationJobState, type DeduplicationJobStatus } from "@nocturne/api-client";
  import { untrack } from "svelte";
  import { fresh } from "#lib/api/fresh-query.js";
  import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    open: boolean;
    isDeduplicating?: boolean;
  }

  let { open = $bindable(false), isDeduplicating = $bindable(false) }: Props = $props();

  let deduplicationJobId = $state<string | null>(null);
  let deduplicationStatus = $state<DeduplicationJobStatus | null>(null);
  let deduplicationError = $state<string | null>(null);
  let deduplicationStartTime = $state<Date | null>(null);
  let currentRunRead = $state(false);
  let cancelRequested = $state(false);
  let wasOpen = false;

  async function startDeduplication() {
    isDeduplicating = true;
    cancelRequested = false;
    deduplicationJobId = null;
    deduplicationError = null;
    deduplicationStatus = null;
    deduplicationStartTime = new Date();

    try {
      const result = await startDeduplicationJob();
      if (result.jobId) {
        deduplicationJobId = result.jobId;
      } else {
        deduplicationError = "Failed to start deduplication job";
        isDeduplicating = false;
        deduplicationStartTime = null;
      }
    } catch (e) {
      deduplicationError = describeSubmitError(e, "Failed to start deduplication");
      isDeduplicating = false;
      deduplicationStartTime = null;
    }
  }

  async function adoptRunningJob() {
    try {
      const status = (await fresh(getCurrentJobStatus())).run;
      if (
        deduplicationJobId !== null ||
        !status?.jobId ||
        (status.state !== DeduplicationJobState.Pending &&
          status.state !== DeduplicationJobState.Running)
      ) {
        return;
      }
      deduplicationJobId = status.jobId;
      deduplicationStatus = status;
      cancelRequested = false;
      deduplicationStartTime = status.startedAt ? new Date(status.startedAt) : new Date();
      isDeduplicating = true;
    } catch (e) {
      console.error("Failed to get the current deduplication job:", e);
    } finally {
      currentRunRead = true;
    }
  }

  $effect(() => {
    if (!open) {
      wasOpen = false;
      return;
    }
    if (wasOpen) return;
    wasOpen = true;
    if (untrack(() => deduplicationJobId) === null) {
      currentRunRead = false;
      void adoptRunningJob();
    }
  });

  async function pollDeduplicationStatus() {
    if (!deduplicationJobId) return;

    try {
      const status = await fresh(getDeduplicationJobStatus(deduplicationJobId));
      if (status) {
        deduplicationStatus = status;

        if (
          status.state === DeduplicationJobState.Completed ||
          status.state === DeduplicationJobState.Failed ||
          status.state === DeduplicationJobState.Cancelled
        ) {
          isDeduplicating = false;
          void getCurrentJobStatus().refresh();

          if (status.state === DeduplicationJobState.Failed) {
            deduplicationError = "The deduplication job failed. Try again.";
          }

          const elapsed = deduplicationStartTime
            ? Date.now() - deduplicationStartTime.getTime()
            : 0;
          const twoMinutes = 2 * 60 * 1000;

          if (!open || elapsed > twoMinutes) {
            if (status.state === DeduplicationJobState.Completed) {
              const processed = plural(status.result?.totalRecordsProcessed ?? 0, [
                "# record",
                "# records",
              ]);
              const groups = plural(status.result?.duplicateGroupsFound ?? 0, [
                "# duplicate group",
                "# duplicate groups",
              ]);
              toast.success("Deduplication complete", {
                description: `Processed ${processed}, found ${groups}`,
              });
            } else if (status.state === DeduplicationJobState.Failed) {
              toast.error("Deduplication failed", {
                description: "The job did not finish. Try again.",
              });
            } else if (status.state === DeduplicationJobState.Cancelled) {
              toast.info("Deduplication canceled");
            }
          }

          deduplicationStartTime = null;
        }
      }
    } catch (e) {
      console.error("Failed to get deduplication status:", e);
    }
  }

  refreshOnVisible(
    () => void pollDeduplicationStatus(),
    2000,
    () => deduplicationJobId !== null && isDeduplicating
  );

  async function cancelDeduplication() {
    if (!deduplicationJobId) return;

    try {
      const result = await cancelDeduplicationJob(deduplicationJobId);
      cancelRequested = result.cancelled === true;
    } catch (e) {
      console.error("Failed to cancel deduplication:", e);
    }
  }

  function closeDeduplicationDialog() {
    open = false;
    if (!isDeduplicating) {
      deduplicationJobId = null;
      deduplicationStatus = null;
      deduplicationError = null;
      deduplicationStartTime = null;
    }
  }
</script>

<Dialog.Root bind:open onOpenChange={(o) => !o && closeDeduplicationDialog()}>
  <Dialog.Content class="max-w-md">
    <Dialog.Header>
      <Dialog.Title class="flex items-center gap-2">
        <Link2 class="h-5 w-5 text-primary" />
        Deduplicate records
      </Dialog.Title>
      <Dialog.Description>
        Link records from multiple data sources that represent the same underlying event
      </Dialog.Description>
    </Dialog.Header>

    <div class="space-y-4 py-4">
      {#if deduplicationError}
        <div class="rounded-lg border border-destructive/30 bg-destructive/10 p-4">
          <div class="flex items-center gap-2 text-destructive">
            <AlertCircle class="h-5 w-5" />
            <span class="font-medium">Error</span>
          </div>
          <p class="text-sm text-destructive mt-1">
            {deduplicationError}
          </p>
        </div>
      {:else if deduplicationStatus?.state === DeduplicationJobState.Completed}
        <div class="rounded-lg border border-success/30 bg-success/10 p-4">
          <div class="flex items-center gap-2 text-success">
            <CheckCircle class="h-5 w-5" />
            <span class="font-medium">Deduplication complete</span>
          </div>
          {#if deduplicationStatus.result}
            <div class="mt-3 space-y-1 text-sm text-success">
              <div class="flex justify-between">
                <span>Records processed:</span>
                <span class="font-mono">
                  {formatNumber(deduplicationStatus.result.totalRecordsProcessed)}
                </span>
              </div>
              <div class="flex justify-between">
                <span>Groups created:</span>
                <span class="font-mono">
                  {formatNumber(deduplicationStatus.result.canonicalGroupsCreated)}
                </span>
              </div>
              <div class="flex justify-between">
                <span>Duplicates found:</span>
                <span class="font-mono">
                  {formatNumber(deduplicationStatus.result.duplicateGroupsFound)}
                </span>
              </div>
            </div>
          {/if}
        </div>
      {:else if deduplicationStatus?.state === DeduplicationJobState.Cancelled}
        <div class="rounded-lg border border-warning/30 bg-warning/10 p-4">
          <div class="flex items-center gap-2 text-warning">
            <AlertTriangle class="h-5 w-5" />
            <span class="font-medium">Job canceled</span>
          </div>
        </div>
      {:else if isDeduplicating}
        <div class="space-y-4">
          <div class="flex items-center gap-3">
            <Loader2 class="h-5 w-5 shrink-0 animate-spin text-primary" />
            <div>
              <p class="font-medium">Running deduplication...</p>
              <p class="text-sm text-muted-foreground">
                {deduplicationStatus?.progress?.currentPhase ?? "Initializing"}
              </p>
            </div>
          </div>

          {#if deduplicationStatus?.progress}
            <div class="space-y-2">
              <div class="flex justify-between text-sm">
                <span class="text-muted-foreground">Progress</span>
                <span class="font-medium">
                  {onePlacePercent(deduplicationStatus.progress.percentComplete ?? 0)}
                </span>
              </div>
              <div class="w-full h-2 bg-muted rounded-full overflow-hidden forced-colors:border">
                <div
                  class="h-full w-(--progress) bg-primary forced-colors:bg-system-text transition-all duration-300"
                  style:--progress="{deduplicationStatus.progress.percentComplete ?? 0}%"
                ></div>
              </div>
              <div class="grid grid-cols-2 gap-2 text-xs text-muted-foreground">
                <div>
                  Processed: {formatNumber(deduplicationStatus.progress.processedRecords)} /
                  {formatNumber(deduplicationStatus.progress.totalRecords)}
                </div>
                <div class="text-right">
                  Groups: {formatNumber(deduplicationStatus.progress.groupsFound)}
                </div>
              </div>
            </div>
          {/if}

          <p class="text-xs text-muted-foreground">
            You can close this dialog. The job continues in the background. Open this dialog again
            to see its progress.
          </p>
        </div>
      {:else if currentRunRead}
        <div class="rounded-lg border bg-muted/50 p-4">
          <p class="text-sm text-muted-foreground">
            This process scans all your glucose records, treatments, and state spans. It links
            records that represent the same event from different data sources.
          </p>
          <ul class="mt-3 text-sm text-muted-foreground list-disc list-inside space-y-1">
            <li>Records within 30 seconds are considered potential matches</li>
            <li>Matching criteria include timestamps and values</li>
            <li>Original data is preserved. Only links are created</li>
            <li>Safe to run multiple times</li>
          </ul>
        </div>
      {/if}
    </div>

    <Dialog.Footer>
      <Button variant="outline" onclick={closeDeduplicationDialog}>
        {deduplicationStatus?.state === DeduplicationJobState.Completed ? "Done" : "Close"}
      </Button>
      {#if isDeduplicating}
        <Button variant="destructive" disabled={cancelRequested} onclick={cancelDeduplication}>
          {cancelRequested ? "Canceling..." : "Cancel job"}
        </Button>
      {:else if
        currentRunRead &&
        (!deduplicationStatus ||
          deduplicationStatus.state === DeduplicationJobState.Failed ||
          deduplicationStatus.state === DeduplicationJobState.Cancelled)
      }
        <Button onclick={startDeduplication}>
          <Link2 class="h-4 w-4" />
          Start deduplication
        </Button>
      {/if}
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
