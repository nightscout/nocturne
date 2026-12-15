<script lang="ts">
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { getAppBuildRuns } from "#lib/api/generated/appBuilds.generated.remote.js";
  import { formatDateTime } from "#lib/utils/formatting.js";
  import { httpsHref } from "#lib/utils/url.js";
  import { describeError, runStateLabel } from "./app-builds-copy.svelte";
  import RunDetails from "./RunDetails.svelte";
  import { pollIntervalMs } from "./run-progress.js";
  import RunsPoller from "./RunsPoller.svelte";

  interface Props {
    targetId: string;
    /** Poll even with no run in progress: a build was just started and its run is not listed yet. */
    expectingRun?: boolean;
    pollMs?: number;
  }

  let { targetId, expectingRun = false, pollMs = 10_000 }: Props = $props();

  const runsQuery = $derived(getAppBuildRuns(targetId));
  const runs = $derived(runsQuery.current ?? []);
  const interval = $derived(
    expectingRun
      ? pollMs
      : pollIntervalMs(
          runs.map((run) => run.state),
          pollMs
        )
  );
  // A read that fails leaves the query's last answer in place, so the list stays beside the error.
  const runsError = $derived(runsQuery.error ? describeError(runsQuery.error) : undefined);

  const uid = $props.id();

  /**
   * The runs the person opened or closed, by run id. A run not in it shows its details only while
   * it is the newest.
   */
  const toggled = $state<Record<number, boolean>>({});
  const isOpen = (runId: number | undefined, index: number) => toggled[runId ?? 0] ?? index === 0;
</script>

{#if interval !== undefined}
  {#key interval}
    <RunsPoller refresh={() => void runsQuery.refresh()} intervalMs={interval} />
  {/key}
{/if}

<div class="space-y-3">
  <h3 class="font-medium">Recent builds</h3>
  <p class="text-sm text-muted-foreground">
    Select Details on a build to see its steps and its files. When a build succeeds, download the
    APK file from the files of the build.
  </p>
  {#if runsError}
    <p role="alert" class="text-sm text-destructive">
      {runsError}
      {#if runs.length > 0}
        This is the last list that Nocturne got from GitHub.
      {/if}
    </p>
  {/if}
  {#if runs.length === 0}
    {#if !runsError}
      <p class="text-sm text-muted-foreground">No builds yet.</p>
    {/if}
  {:else}
    <ul class="divide-y overflow-hidden rounded-lg border" aria-label="Recent builds">
      {#each runs as run, index (run.id)}
        {@const href = httpsHref(run.htmlUrl)}
        {@const open = isOpen(run.id, index)}
        {@const detailsId = `${uid}-run-${run.id}`}
        {@const titleId = `${detailsId}-title`}
        {@const toggleId = `${detailsId}-toggle`}
        <li>
          <div class="flex flex-wrap items-center justify-between gap-2 p-3">
            <div class="min-w-0 space-y-1">
              <p id={titleId} class="truncate text-sm font-medium">
                {run.title ?? `#${run.runNumber}`}
              </p>
              <p class="text-xs text-muted-foreground">
                {formatDateTime(run.createdAt)}
              </p>
            </div>
            <div class="flex items-center gap-3">
              <Badge variant="secondary">{runStateLabel(run.state)}</Badge>
              <Button
                id={toggleId}
                variant="subtle"
                size="xs"
                class="group"
                aria-expanded={open}
                aria-controls={open ? detailsId : undefined}
                aria-labelledby={`${toggleId} ${titleId}`}
                onclick={() => (toggled[run.id ?? 0] = !open)}
              >
                <ChevronRight
                  class="transition-transform group-aria-expanded:rotate-90 motion-reduce:transition-none"
                  aria-hidden="true"
                />
                Details
              </Button>
              {#if href}
                <!-- eslint-disable svelte/no-navigation-without-resolve -- a GitHub page, not an app route -->
                <a
                  class="inline-flex items-center gap-1 text-sm underline"
                  {href}
                  target="_blank"
                  rel="noreferrer"
                >
                  <ExternalLink class="h-3.5 w-3.5" />
                  Open on GitHub
                </a>
                <!-- eslint-enable svelte/no-navigation-without-resolve -->
              {/if}
            </div>
          </div>
          {#if open && run.id !== undefined}
            <div id={detailsId}>
              <RunDetails {targetId} runId={run.id} listedState={run.state} {pollMs} />
            </div>
          {/if}
        </li>
      {/each}
    </ul>
  {/if}
</div>
