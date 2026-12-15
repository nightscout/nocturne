<script lang="ts">
  import Ban from "@lucide/svelte/icons/ban";
  import Check from "@lucide/svelte/icons/check";
  import Circle from "@lucide/svelte/icons/circle";
  import CircleQuestionMark from "@lucide/svelte/icons/circle-question-mark";
  import Download from "@lucide/svelte/icons/download";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import LoaderCircle from "@lucide/svelte/icons/loader-circle";
  import Minus from "@lucide/svelte/icons/minus";
  import X from "@lucide/svelte/icons/x";
  import { AppBuildJobState, type AppBuildRun } from "#lib/api/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { getAppBuildRun } from "#lib/api/generated/appBuilds.generated.remote.js";
  import { formatDateTime, formatFileSize } from "#lib/utils/formatting.js";
  import { cn } from "#lib/utils/index.js";
  import { httpsHref } from "#lib/utils/url.js";
  import {
    describeRunError,
    fileEarlierAttemptText,
    fileExpiredText,
    fileKeptText,
    jobStateLabel,
    jobTimesText,
    noFilesText,
    noStepsText,
  } from "./app-builds-copy.svelte";
  import { pollDelayMs } from "./run-progress.js";
  import RunsPoller from "./RunsPoller.svelte";

  interface Props {
    targetId: string;
    runId: number;
    /** The run as the run list has it, which is read apart from these details. */
    listed: AppBuildRun;
    pollMs: number;
  }

  let { targetId, runId, listed, pollMs }: Props = $props();

  const stepsHeadingId = $props.id();

  const detailsQuery = $derived(getAppBuildRun({ targetId, runId: String(runId) }));
  const details = $derived(detailsQuery.current);
  const runState = $derived(details?.run?.state ?? listed.state);
  // A read that fails leaves the query's last answer in place, so the details stay beside the error.
  const detailsError = $derived(
    detailsQuery.error ? describeRunError(detailsQuery.error) : undefined
  );

  const stepIcons = {
    [AppBuildJobState.Queued]: Circle,
    [AppBuildJobState.Running]: LoaderCircle,
    [AppBuildJobState.Succeeded]: Check,
    [AppBuildJobState.Failed]: X,
    [AppBuildJobState.Cancelled]: Ban,
    [AppBuildJobState.Skipped]: Minus,
    [AppBuildJobState.Unknown]: CircleQuestionMark,
  };
</script>

<!--
  Either read can be the older one. Polling until both say the run ended leaves the details with
  the run's last steps and its files, not with the answer from one interval before the end.
-->
<RunsPoller
  refresh={() => detailsQuery.refresh()}
  failed={() => Boolean(detailsQuery.error)}
  delayMs={(failures, now) => pollDelayMs({ runs: [listed, details?.run], pollMs, now, failures })}
/>

<div class="space-y-4 border-t bg-muted/30 p-3">
  {#if detailsError}
    <p role="alert" class="text-sm text-destructive">
      {detailsError}
      {#if details}
        These are the last details that Nocturne got from GitHub.
      {/if}
    </p>
  {/if}
  {#if !details}
    {#if !detailsError}
      <p role="status" class="text-sm text-muted-foreground">
        Nocturne is getting the build details from GitHub.
      </p>
    {/if}
  {:else}
    {@const jobs = details.jobs ?? []}
    {@const artifacts = details.artifacts ?? []}
    <section class="space-y-2">
      <h4 id={stepsHeadingId} class="text-sm font-medium">Steps</h4>
      {#if jobs.length === 0}
        <p class="text-sm text-muted-foreground">{noStepsText(runState)}</p>
      {:else}
        <ul class="space-y-3" aria-labelledby={stepsHeadingId}>
          {#each jobs as job (job.id)}
            {@const jobHref = httpsHref(job.htmlUrl)}
            {@const steps = job.steps ?? []}
            <li class="space-y-1">
              <div class="flex flex-wrap items-center justify-between gap-2">
                <p class="min-w-0 text-sm font-medium break-words">{job.name}</p>
                <div class="flex items-center gap-3">
                  <Badge variant="outline">{jobStateLabel(job.state)}</Badge>
                  {#if jobHref}
                    <!-- eslint-disable svelte/no-navigation-without-resolve -- a GitHub page, not an app route -->
                    <a
                      class="inline-flex items-center gap-1 text-xs underline"
                      href={jobHref}
                      target="_blank"
                      rel="noreferrer"
                    >
                      <ExternalLink class="h-3 w-3" />
                      Open the log <span class="sr-only">of {job.name}</span> on GitHub
                    </a>
                    <!-- eslint-enable svelte/no-navigation-without-resolve -->
                  {/if}
                </div>
              </div>
              {#if job.startedAt}
                <p class="text-xs text-muted-foreground">
                  {jobTimesText(
                    formatDateTime(job.startedAt),
                    job.completedAt ? formatDateTime(job.completedAt) : undefined
                  )}
                </p>
              {/if}
              {#if steps.length > 0}
                <ol class="space-y-0.5 pl-1" aria-label={`Steps of ${job.name}`}>
                  {#each steps as step (step.number)}
                    {@const StepIcon = step.state ? stepIcons[step.state] : Circle}
                    <li
                      class={[
                        "flex items-center gap-2 text-sm",
                        step.state === AppBuildJobState.Skipped && "text-muted-foreground",
                      ]}
                    >
                      <StepIcon
                        class={cn(
                          "h-3.5 w-3.5 shrink-0",
                          step.state === AppBuildJobState.Running && "motion-safe:animate-spin",
                          step.state === AppBuildJobState.Failed && "text-destructive"
                        )}
                        aria-hidden="true"
                      />
                      <span class="min-w-0 break-words">{step.name}</span>
                      <span class="ml-auto shrink-0 text-xs text-muted-foreground">
                        {jobStateLabel(step.state)}
                      </span>
                    </li>
                  {/each}
                </ol>
              {/if}
            </li>
          {/each}
        </ul>
      {/if}
    </section>

    <section class="space-y-2">
      <h4 class="text-sm font-medium">Files</h4>
      {#if artifacts.length === 0}
        <p class="text-sm text-muted-foreground">{noFilesText(runState)}</p>
      {:else}
        <p class="text-sm text-muted-foreground">
          Each Download link goes to GitHub. To download a file, you must be signed in to GitHub in
          this browser, with an account that can see the repository.
        </p>
        <ul class="divide-y rounded-lg border bg-background" aria-label="Files of this build">
          {#each artifacts as artifact (artifact.id)}
            {@const downloadHref = artifact.expired ? undefined : httpsHref(artifact.downloadUrl)}
            <li class="flex flex-wrap items-center justify-between gap-2 p-3">
              <div class="min-w-0 space-y-1">
                <p class="text-sm font-medium break-all">{artifact.name}</p>
                <p class="text-xs text-muted-foreground">
                  {formatFileSize(artifact.sizeInBytes ?? 0)}.
                  {artifact.expired
                    ? fileExpiredText()
                    : fileKeptText(
                        artifact.expiresAt ? formatDateTime(artifact.expiresAt) : undefined
                      )}
                </p>
                {#if artifact.fromEarlierAttempt}
                  <p class="text-xs">{fileEarlierAttemptText()}</p>
                {/if}
              </div>
              {#if downloadHref}
                <!-- eslint-disable svelte/no-navigation-without-resolve -- a GitHub page, not an app route -->
                <a
                  class="inline-flex items-center gap-1 text-sm underline"
                  href={downloadHref}
                  target="_blank"
                  rel="noreferrer"
                >
                  <Download class="h-3.5 w-3.5" />
                  Download <span class="sr-only">{artifact.name}</span>
                </a>
                <!-- eslint-enable svelte/no-navigation-without-resolve -->
              {/if}
            </li>
          {/each}
        </ul>
      {/if}
    </section>
  {/if}
</div>
