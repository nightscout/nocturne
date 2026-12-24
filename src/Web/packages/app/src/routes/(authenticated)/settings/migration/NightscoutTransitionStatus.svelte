<script lang="ts">
  import { formatMediumDateTime, formatNumber, onePlacePercent } from "#lib/utils/formatting.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import CheckCircle2 from "@lucide/svelte/icons/circle-check";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import ArrowRightLeft from "@lucide/svelte/icons/arrow-right-left";
  import ShieldCheck from "@lucide/svelte/icons/shield-check";
  import ShieldAlert from "@lucide/svelte/icons/shield-alert";
  import ShieldOff from "@lucide/svelte/icons/shield-off";
  import Clock from "@lucide/svelte/icons/clock";
  import BarChart3 from "@lucide/svelte/icons/chart-column";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { databaseArtwork } from "#lib/watercolour-icons.js";
  import { resolve } from "$app/paths";
  import { getTransitionStatus } from "#lib/api/generated/nightscoutTransitions.generated.remote.js";
  import { plural } from "#lib/utils/plural.js";
  import { CompatibilityBand, DisconnectBlocker } from "#lib/api/index.js";
  import {
    writeBackPauseReason,
    writeBackPauseRemedy,
  } from "#lib/connectors/write-back-pause.svelte.js";

  const statusQuery = getTransitionStatus();
  const status = $derived(statusQuery.current ?? null);

  function formatTimestamp(ts: Date | string | null | undefined): string {
    if (!ts) return "Never";
    try {
      return formatMediumDateTime(new Date(ts));
    } catch {
      return "Unknown";
    }
  }

  function blockerText(blocker: DisconnectBlocker): string {
    switch (blocker) {
      case DisconnectBlocker.ConnectorNotConfigured:
        return "The Nightscout connector is off or is not set up correctly.";
      case DisconnectBlocker.MigrationNotStarted:
        return "Nocturne has not imported your history yet.";
      case DisconnectBlocker.WriteBackUnhealthy:
        return "The write-back connection is failing.";
      case DisconnectBlocker.WriteBackNotEnabled:
        return "Write-back is turned off.";
      case DisconnectBlocker.WriteBackPaused:
        return status?.writeBack?.pause
          ? `Write-back is paused. ${writeBackPauseReason(status.writeBack.pause)} ${writeBackPauseRemedy()}`
          : `Write-back is paused. ${writeBackPauseRemedy()}`;
      case DisconnectBlocker.CompatibilityBelowThreshold:
        return status?.compatibility?.compatibilityScore == null
          ? "API compatibility is too low. Look at the differences."
          : `API compatibility is ${onePlacePercent(status.compatibility.compatibilityScore)}. Look at the differences.`;
    }
  }

  const recommendationColor = $derived.by(() => {
    switch (status?.recommendation?.status) {
      case "safe":
        return "default" as const;
      case "almost-ready":
        return "secondary" as const;
      default:
        return "destructive" as const;
    }
  });

  const recommendationLabel = $derived.by(() => {
    switch (status?.recommendation?.status) {
      case "safe":
        return "Safe to disconnect";
      case "almost-ready":
        return "Almost ready";
      default:
        return "Not ready";
    }
  });

  function compatibilityBandLabels(): Record<CompatibilityBand, string> {
    return {
      [CompatibilityBand.Excellent]: "Excellent",
      [CompatibilityBand.Good]: "Good",
      [CompatibilityBand.Fair]: "Fair",
      [CompatibilityBand.Poor]: "Poor",
      [CompatibilityBand.Critical]: "Critical",
      [CompatibilityBand.NoData]: "No data",
    };
  }

  const compatibilityBadgeVariants: Record<
    CompatibilityBand,
    "default" | "secondary" | "destructive"
  > = {
    [CompatibilityBand.Excellent]: "default",
    [CompatibilityBand.Good]: "default",
    [CompatibilityBand.Fair]: "secondary",
    [CompatibilityBand.Poor]: "destructive",
    [CompatibilityBand.Critical]: "destructive",
    [CompatibilityBand.NoData]: "secondary",
  };

  const compatibilityBand = $derived(status?.compatibility?.band ?? CompatibilityBand.NoData);
  const compatibilityBadgeVariant = $derived(compatibilityBadgeVariants[compatibilityBand]);
  const compatibilityBadgeLabel = $derived(compatibilityBandLabels()[compatibilityBand]);
</script>

{#if statusQuery.loading}
  <div class="flex items-center justify-center py-12">
    <Loader2 class="h-8 w-8 animate-spin text-muted-foreground" />
  </div>
{:else if statusQuery.error}
  <Alert.Root variant="destructive">
    <AlertTriangle class="h-4 w-4" />
    <Alert.Title>Could not load the Nightscout status</Alert.Title>
    <Alert.Description>Reload the page to try again.</Alert.Description>
  </Alert.Root>
{:else if status}
  <div class="space-y-6">
    <Card>
      <CardHeader>
        <div class="flex flex-wrap items-center justify-between gap-2">
          <CardTitle>Migration status</CardTitle>
          <Badge variant={status.migration?.isComplete ? "default" : "secondary"}>
            {#if status.migration?.isComplete}
              <CheckCircle2 class="h-3 w-3" />
              Complete
            {:else}
              <Loader2 class="h-3 w-3 animate-spin" />
              In progress
            {/if}
          </Badge>
        </div>
        <CardDescription>The number of records from Nightscout, by data type.</CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        {#if Object.keys(status.migration?.recordCounts ?? {}).length > 0}
          <dl class="grid grid-cols-2 gap-x-6 gap-y-4 @sm:grid-cols-3">
            {#each
              Object.entries(status.migration?.recordCounts ?? {}) as [dataType, count] (dataType)
            }
              <div>
                <dt class="text-sm text-muted-foreground capitalize">{dataType}</dt>
                <dd class="text-xl font-semibold tabular-nums">{formatNumber(count)}</dd>
              </div>
            {/each}
          </dl>
        {:else}
          <EmptyState art={databaseArtwork} size="compact" title="No migration data yet" />
        {/if}

        <Separator />

        <div class="flex items-center gap-2 text-sm text-muted-foreground">
          <Clock class="h-4 w-4" />
          <span>Last sync: {formatTimestamp(status.migration?.lastSyncTime)}</span>
        </div>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <div class="flex flex-wrap items-center justify-between gap-2">
          <CardTitle>Write-back health</CardTitle>
          <Badge
            variant={
              !status.writeBack?.enabled
                ? "secondary"
                : status.writeBack.circuitBreakerOpen
                  ? "destructive"
                  : status.writeBack.pause != null
                    ? "warning"
                    : "default"
            }
          >
            {#if !status.writeBack?.enabled}
              <ShieldOff class="h-3 w-3" />
              Off
            {:else if status.writeBack.circuitBreakerOpen}
              <ShieldAlert class="h-3 w-3" />
              Failing
            {:else if status.writeBack.pause != null}
              <ShieldAlert class="h-3 w-3" />
              Paused
            {:else}
              <ShieldCheck class="h-3 w-3" />
              Healthy
            {/if}
          </Badge>
        </div>
        <CardDescription>
          The writes that Nocturne sends back to your Nightscout site.
        </CardDescription>
      </CardHeader>
    </Card>

    {#if status.compatibility}
      <Card>
        <CardHeader>
          <div class="flex flex-wrap items-center justify-between gap-2">
            <CardTitle>API compatibility</CardTitle>
            <Badge variant={compatibilityBadgeVariant} data-testid="compatibility-badge">
              {#if compatibilityBadgeVariant === "default"}
                <CheckCircle2 class="h-3 w-3" />
              {:else if compatibilityBadgeVariant === "destructive"}
                <AlertCircle class="h-3 w-3" />
              {:else}
                <BarChart3 class="h-3 w-3" />
              {/if}
              {compatibilityBadgeLabel}
            </Badge>
          </div>
          <CardDescription>
            Nocturne compares its API responses with the responses from your Nightscout site.
          </CardDescription>
        </CardHeader>
        <CardContent class="space-y-4">
          <dl class="grid grid-cols-3 gap-x-6 gap-y-4">
            <div>
              <dt class="text-sm text-muted-foreground">Score</dt>
              <dd class="text-2xl font-semibold tabular-nums">
                {status.compatibility.compatibilityScore != null
                  ? onePlacePercent(status.compatibility.compatibilityScore)
                  : "--"}
              </dd>
            </div>
            <div>
              <dt class="text-sm text-muted-foreground">Comparisons</dt>
              <dd class="text-xl font-semibold tabular-nums">
                {formatNumber(status.compatibility.totalComparisons)}
              </dd>
            </div>
            <div>
              <dt class="text-sm text-muted-foreground">Discrepancies</dt>
              <dd class="text-xl font-semibold tabular-nums text-destructive">
                {formatNumber(status.compatibility.discrepancies)}
              </dd>
            </div>
          </dl>
        </CardContent>
      </Card>
    {/if}

    <Card>
      <CardHeader>
        <CardTitle>Safe to disconnect</CardTitle>
        <CardDescription>Shows if you can safely stop using your Nightscout site.</CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="flex items-center gap-3">
          <Badge variant={recommendationColor} size="lg">
            {#if status.recommendation?.status === "safe"}
              <CheckCircle2 class="h-4 w-4" />
            {:else if status.recommendation?.status === "almost-ready"}
              <Clock class="h-4 w-4" />
            {:else}
              <AlertCircle class="h-4 w-4" />
            {/if}
            {recommendationLabel}
          </Badge>

          {#if
            status.recommendation?.status === "almost-ready" &&
            status.recommendation?.stabilityDaysRemaining != null
          }
            <span class="text-sm text-muted-foreground">
              {plural(status.recommendation.stabilityDaysRemaining, [
                "# stability day remaining",
                "# stability days remaining",
              ])}
            </span>
          {/if}
        </div>

        {#if (status.recommendation?.blockers?.length ?? 0) > 0}
          <Separator />
          <div class="space-y-2">
            <p class="text-sm font-medium">Blockers</p>
            <ul class="space-y-1.5">
              {#each status.recommendation?.blockers ?? [] as blocker (blocker)}
                <li class="flex items-start gap-2 text-sm text-muted-foreground">
                  <AlertCircle class="h-4 w-4 mt-0.5 shrink-0 text-destructive" />
                  {blockerText(blocker)}
                </li>
              {/each}
            </ul>
          </div>
        {/if}

        {#if status.recommendation?.status === "safe"}
          <Separator />
          <Button variant="outline" href={resolve("settings/connectors")}>
            Go to connector settings
            <ArrowRightLeft class="h-4 w-4 ml-2" />
          </Button>
        {/if}
      </CardContent>
    </Card>
  </div>
{/if}
