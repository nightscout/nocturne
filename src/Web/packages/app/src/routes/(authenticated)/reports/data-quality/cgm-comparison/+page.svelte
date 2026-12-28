<script lang="ts">
  import { resolve } from "$app/paths";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import GitCompareArrows from "@lucide/svelte/icons/git-compare-arrows";
  import { getCgmComparison } from "#lib/api/reports.remote.js";
  import { getRangeAnalytics } from "#lib/api/generated/statistics.generated.remote.js";
  import { readOverReportRange } from "#lib/hooks/report-range-read.js";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import PairedGlucoseScatter from "#lib/components/reports/cgm-comparison/PairedGlucoseScatter.svelte";
  import { bgDelta, bgLabel, bgText, onePlacePercent } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";

  const params = requireDateParamsContext(14);

  const sent = documentAnswers();
  const readAnalytics = sent.over("getRangeAnalytics", getRangeAnalytics);
  const resource = contextResource(
    () => readOverReportRange(params.dateRangeInput, readAnalytics, { sent }),
    {
      errorTitle: "Error loading CGM comparison",
    }
  );

  // The unattributed bucket carries no device id, so it can never be a comparison side.
  const devices = $derived(
    (resource.current?.contributingDevices ?? []).filter((d) => d.patientDeviceId)
  );

  let chosenA = $state<string | null>(null);
  let chosenB = $state<string | null>(null);
  let toleranceMinutes = $state(5);

  // A pick is dropped once the device stops contributing to the range, so changing the range
  // can never fire a comparison against a device that has no readings in it.
  const stillContributing = (choice: string | null) =>
    devices.some((d) => d.patientDeviceId === choice) ? choice : null;

  const deviceAId = $derived(stillContributing(chosenA) ?? devices[0]?.patientDeviceId ?? null);
  const deviceBId = $derived(
    stillContributing(chosenB) ??
      devices.find((d) => d.patientDeviceId !== deviceAId)?.patientDeviceId ??
      null
  );
  const nameOf = (id: string | null) => devices.find((d) => d.patientDeviceId === id)?.name ?? "";
  const comparable = $derived(
    devices.length >= 2 && deviceAId !== null && deviceBId !== null && deviceAId !== deviceBId
  );

  const query = $derived(
    comparable
      ? getCgmComparison({
          ...params.dateRangeInput,
          deviceAId: deviceAId!,
          deviceBId: deviceBId!,
          toleranceMinutes,
        })
      : undefined
  );

  const comparison = $derived(query?.current);
  const metrics = $derived(comparison?.metrics);

  const comparisonError = $derived(
    query?.error ? remoteErrorMessage(query.error, "The comparison could not be loaded.") : null
  );

  const toleranceOptions = [5, 10, 15];
  const percent = (value: number | undefined) =>
    value === undefined ? "-" : onePlacePercent(value);
</script>

{#if resource.current}
  <div class="@container space-y-6">
    <div class="space-y-3">
      <a
        href={resolve("reports/data-quality")}
        class="inline-flex items-center gap-1 text-sm text-muted-foreground hover:text-foreground print:hidden"
      >
        <ArrowLeft class="h-4 w-4" />
        Data quality
      </a>
      <div class="flex items-center gap-3">
        <div
          class="flex h-10 w-10 items-center justify-center rounded-lg bg-primary/10 print:hidden"
        >
          <GitCompareArrows class="h-5 w-5 text-primary" />
        </div>
        <div>
          <p class="text-muted-foreground">Readings from two sensors matched to the same moment</p>
        </div>
      </div>
    </div>

    {#if devices.length < 2}
      <Card>
        <CardContent variant="muted" class="pt-6">
          Two registered CGMs need readings in this range to compare. This range has
          {devices.length}.
        </CardContent>
      </Card>
    {:else}
      <Card class="print:hidden">
        <CardHeader class="pb-3">
          <CardTitle class="text-base">Devices</CardTitle>
          <CardDescription>
            Relative figures are measured against the reference device.
          </CardDescription>
        </CardHeader>
        <CardContent class="flex flex-wrap items-end gap-4">
          <div class="flex min-w-48 flex-col gap-1">
            <label for="cgm-a" class="text-sm text-muted-foreground">Device</label>

            <Select.Root type="single" value={deviceAId ?? ""} onValueChange={(v) => (chosenA = v)}>
              <Select.Trigger id="cgm-a" class="w-full">{nameOf(deviceAId)}</Select.Trigger>
              <Select.Content>
                {#each devices as device (device.patientDeviceId)}
                  <Select.Item value={device.patientDeviceId!} label={device.name ?? ""} />
                {/each}
              </Select.Content>
            </Select.Root>
          </div>

          <div class="flex min-w-48 flex-col gap-1">
            <label for="cgm-b" class="text-sm text-muted-foreground">Reference</label>

            <Select.Root type="single" value={deviceBId ?? ""} onValueChange={(v) => (chosenB = v)}>
              <Select.Trigger id="cgm-b" class="w-full">{nameOf(deviceBId)}</Select.Trigger>
              <Select.Content>
                {#each devices as device (device.patientDeviceId)}
                  <Select.Item value={device.patientDeviceId!} label={device.name ?? ""} />
                {/each}
              </Select.Content>
            </Select.Root>
          </div>

          <div class="flex min-w-40 flex-col gap-1">
            <label for="cgm-tolerance" class="text-sm text-muted-foreground">Match within</label>
            <Select.Root
              type="single"
              value={String(toleranceMinutes)}
              onValueChange={(v) => (toleranceMinutes = Number(v))}
            >
              <Select.Trigger id="cgm-tolerance" class="w-full">
                {toleranceMinutes} minutes
              </Select.Trigger>
              <Select.Content>
                {#each toleranceOptions as option (option)}
                  <Select.Item value={String(option)} label="{option} minutes" />
                {/each}
              </Select.Content>
            </Select.Root>
          </div>
        </CardContent>
      </Card>

      {#if !comparable}
        <Card>
          <CardContent variant="muted" class="pt-6">
            Pick two different devices to compare.
          </CardContent>
        </Card>
      {:else if comparisonError}
        <Card>
          <CardContent variant="muted" class="pt-6" role="alert">
            {comparisonError}
          </CardContent>
        </Card>
      {:else if comparison}
        <Card>
          <CardHeader class="pb-3">
            <CardTitle class="text-base">Agreement</CardTitle>
            <CardDescription>
              {comparison.deviceAName} against the reference {comparison.deviceBName}, readings
              matched within {comparison.toleranceMinutes} minutes.
            </CardDescription>
          </CardHeader>
          <CardContent>
            {#if metrics}
              <dl class="grid grid-cols-2 gap-4 @md:grid-cols-5">
                <div>
                  <dt class="text-xs text-muted-foreground">Paired readings</dt>
                  <dd class="text-xl font-semibold tabular-nums">{metrics.pairCount}</dd>
                </div>
                <div>
                  <dt class="text-xs text-muted-foreground">
                    Mean absolute difference ({bgLabel()})
                  </dt>
                  <dd class="text-xl font-semibold tabular-nums">
                    {bgText(metrics.meanAbsoluteDifferenceMgdl ?? 0)}
                  </dd>
                </div>
                <div>
                  <dt class="text-xs text-muted-foreground">MARD</dt>
                  <dd class="text-xl font-semibold tabular-nums">{percent(metrics.mardPercent)}</dd>
                </div>
                <div>
                  <dt class="text-xs text-muted-foreground">Bias ({bgLabel()})</dt>
                  <dd class="text-xl font-semibold tabular-nums">
                    {bgDelta(metrics.biasMgdl ?? 0)}
                  </dd>
                </div>
                <div>
                  <dt class="text-xs text-muted-foreground">
                    Within {bgText(15)} {bgLabel()} or 15%
                  </dt>
                  <dd class="text-xl font-semibold tabular-nums">
                    {percent(metrics.within15Percent)}
                  </dd>
                </div>
              </dl>
            {:else}
              <p class="text-sm text-muted-foreground">
                No paired readings in this range at this tolerance.
              </p>
            {/if}
            <p class="mt-4 text-xs text-muted-foreground">
              {comparison.deviceAName}:
              {plural(comparison.readingCountA ?? 0, ["# reading", "# readings"])},
              {comparison.unpairedCountA} unpaired. {comparison.deviceBName}:
              {plural(comparison.readingCountB ?? 0, ["# reading", "# readings"])},
              {comparison.unpairedCountB} unpaired.
            </p>
          </CardContent>
        </Card>

        {#if metrics}
          <Card>
            <CardHeader class="pb-3">
              <CardTitle class="text-base">Paired readings</CardTitle>
              <CardDescription>
                Each point is one matched pair. The dashed line is where the two read the same
                value.
              </CardDescription>
            </CardHeader>
            <CardContent>
              <PairedGlucoseScatter
                pairs={comparison.pairs ?? []}
                nameA={comparison.deviceAName ?? ""}
                nameB={comparison.deviceBName ?? ""}
              />
            </CardContent>
          </Card>
        {/if}
      {/if}
    {/if}
  </div>
{/if}
