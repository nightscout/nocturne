<script lang="ts">
  import Link from "@lucide/svelte/icons/link";
  import { page } from "$app/state";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { onMount } from "svelte";
  import { getCompatibilityData } from "./data.remote";
  import { formatDateTimeCompact, onePlacePercent } from "#lib/utils/formatting.js";
  import { formatElapsedMs } from "#lib/utils/duration.svelte.js";
  import { getMatchTypeDisplay } from "#lib/utils/compatibility-match.svelte.js";
  import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as Table from "#lib/components/ui/table/index.js";

  const POLL_INTERVAL_MS = 5000;

  const urlParams = $derived({
    requestPath: page.url.searchParams.get("requestPath") || undefined,
    overallMatch: page.url.searchParams.get("overallMatch")
      ? parseInt(page.url.searchParams.get("overallMatch")!)
      : undefined,
    requestMethod: page.url.searchParams.get("requestMethod") || undefined,
    count: parseInt(page.url.searchParams.get("count") || "100", 10),
    skip: parseInt(page.url.searchParams.get("skip") || "0", 10),
  });

  const compatibilityQuery = $derived(getCompatibilityData(urlParams));

  const analyses = $derived(compatibilityQuery.current?.analyses ?? []);
  const metrics = $derived(
    compatibilityQuery.current?.metrics ?? {
      totalRequests: 0,
      compatibilityScore: 0,
      criticalDifferences: 0,
      averageNocturneResponseTime: 0,
    }
  );

  const config = $derived(compatibilityQuery.current?.config ?? { nightscoutUrl: "" });
  const filters = $derived(
    compatibilityQuery.current?.filters ?? { requestPath: "", requestMethod: "", overallMatch: "" }
  );

  let isPolling = $state(true);
  let lastUpdate = $state<Date | null>(null);
  let nocturneUrl = $state("");

  $effect(() => {
    if (compatibilityQuery.current) lastUpdate = new Date();
  });

  refreshOnVisible(
    () => void compatibilityQuery.refresh(),
    POLL_INTERVAL_MS,
    () => isPolling
  );

  let filterPath = $state("");
  let filterMethod = $state("");
  let filterMatch = $state("");
  const matchOptions = [
    { value: "", label: "All" },
    { value: "0", label: "Perfect" },
    { value: "1", label: "Minor differences" },
    { value: "2", label: "Major differences" },
    { value: "3", label: "Critical" },
  ];
  let showCompatible = $state(false);

  // The inputs take the filters the server accepted once per address. A refetch of the same address
  // must not overwrite what the person has typed since.
  let seededFor: string | undefined;
  $effect(() => {
    const address = page.url.search;
    if (!compatibilityQuery.current || address === seededFor) return;
    seededFor = address;
    filterPath = filters.requestPath || "";
    filterMethod = filters.requestMethod || "";
    filterMatch = filters.overallMatch || "";
  });

  function isCompatible(matchType: number | undefined) {
    if (matchType === undefined) return false;
    return matchType === 0 || matchType === 1;
  }

  onMount(() => {
    nocturneUrl = `${window.location.protocol}//${window.location.host}`;
  });

  function applyFilters() {
    const params = new URLSearchParams(
      Object.entries({
        requestPath: filterPath,
        requestMethod: filterMethod,
        overallMatch: filterMatch,
      }).filter(([, value]) => value)
    );

    goto(resolve(`compatibility?${params.toString()}`));
  }

  function clearFilters() {
    filterPath = "";
    filterMethod = "";
    filterMatch = "";
    goto(resolve("compatibility"));
  }

  let filteredAnalyses = $derived(
    showCompatible ? analyses : analyses.filter((a) => !isCompatible(a.overallMatch))
  );
</script>

<div class="@container container mx-auto p-3 @md:p-6 space-y-6">
  <div class="flex flex-col gap-3 @lg:flex-row @lg:justify-between @lg:items-center">
    <div class="flex items-center gap-3">
      <Link class="size-6 text-primary" />
      <h1 class="text-3xl font-bold">Compatibility testing</h1>
    </div>
    <div class="flex flex-wrap gap-2 items-center">
      {#if lastUpdate}
        <span class="text-sm text-muted-foreground">
          Last update: {formatDateTimeCompact(lastUpdate.toISOString())}
        </span>
      {/if}
      <Button
        variant={isPolling ? "default" : "secondary"}
        onclick={() => (isPolling = !isPolling)}
      >
        {isPolling ? "Polling active" : "Polling paused"}
      </Button>
    </div>
  </div>

  <Card.Root>
    <Card.Header>
      <Card.Title><h2 class="text-xl font-semibold">Configuration</h2></Card.Title>
    </Card.Header>
    <Card.Content class="grid grid-cols-1 @lg:grid-cols-2 gap-4">
      <div>
        <p class="text-sm text-muted-foreground">Nightscout URL</p>
        <p class="font-mono text-sm break-all">
          {config.nightscoutUrl || "Not configured"}
        </p>
      </div>
      <div>
        <p class="text-sm text-muted-foreground">Nocturne URL</p>
        <p class="font-mono text-sm break-all">{nocturneUrl || "Auto-detecting..."}</p>
      </div>
    </Card.Content>
  </Card.Root>

  <div class="grid grid-cols-1 @xl:grid-cols-2 @5xl:grid-cols-4 gap-4">
    <Card.Root size="sm">
      <Card.Title variant="muted"><h3 class="text-sm font-normal">Total requests</h3></Card.Title>
      <p class="text-3xl font-bold">{metrics.totalRequests || 0}</p>
    </Card.Root>
    <Card.Root size="sm">
      <Card.Title variant="muted"
        ><h3 class="text-sm font-normal">Compatibility score</h3></Card.Title
      >
      <p class="text-3xl font-bold">
        {onePlacePercent(metrics.compatibilityScore || 0)}
      </p>
    </Card.Root>
    <Card.Root size="sm">
      <Card.Title variant="muted"><h3 class="text-sm font-normal">Critical issues</h3></Card.Title>
      <p class="text-3xl font-bold text-destructive">
        {metrics.criticalDifferences || 0}
      </p>
    </Card.Root>
    <Card.Root size="sm">
      <Card.Title variant="muted"><h3 class="text-sm font-normal">Avg response time</h3></Card.Title
      >
      <p class="text-3xl font-bold">
        {formatElapsedMs(metrics.averageNocturneResponseTime || 0)}
      </p>
    </Card.Root>
  </div>

  <Card.Root>
    <Card.Header>
      <Card.Title><h2 class="text-xl font-semibold">Filters</h2></Card.Title>
    </Card.Header>
    <Card.Content class="space-y-4">
      <div class="grid grid-cols-1 @xl:grid-cols-2 @4xl:grid-cols-4 gap-4">
        <div>
          <Label for="filterPath" class="mb-1">Request path</Label>
          <Input
            type="text"
            id="filterPath"
            bind:value={filterPath}
            placeholder="/api/v1/entries"
          />
        </div>
        <div>
          <Label for="filterMethod" class="mb-1">Method</Label>
          <Select.Root type="single" bind:value={filterMethod}>
            <Select.Trigger id="filterMethod" class="w-full">
              {filterMethod || "All"}
            </Select.Trigger>
            <Select.Content>
              <Select.Item value="" label="All" />
              <Select.Item value="GET" label="GET" />
              <Select.Item value="POST" label="POST" />
              <Select.Item value="PUT" label="PUT" />
              <Select.Item value="DELETE" label="DELETE" />
            </Select.Content>
          </Select.Root>
        </div>
        <div>
          <Label for="filterMatch" class="mb-1">Match type</Label>
          <Select.Root type="single" bind:value={filterMatch}>
            <Select.Trigger id="filterMatch" class="w-full">
              {matchOptions.find((o) => o.value === filterMatch)?.label ?? "All"}
            </Select.Trigger>
            <Select.Content>
              {#each matchOptions as option (option.value)}
                <Select.Item value={option.value} label={option.label} />
              {/each}
            </Select.Content>
          </Select.Root>
        </div>
        <div class="flex items-end gap-2">
          <Button onclick={applyFilters}>Apply</Button>
          <Button variant="secondary" onclick={clearFilters}>Clear</Button>
        </div>
      </div>
      <Label variant="option">
        <Checkbox bind:checked={showCompatible} />
        Show compatible requests (perfect & minor differences)
      </Label>
    </Card.Content>
  </Card.Root>

  <Card.Root size="flush">
    <div class="px-6 py-4 border-b">
      <h2 class="text-xl font-semibold">
        Recent requests ({filteredAnalyses.length}{showCompatible ? "" : " incompatible"})
      </h2>
    </div>
    <Table.Root>
      <Table.Header>
        <Table.Row>
          <Table.Head>Time</Table.Head>
          <Table.Head>Method</Table.Head>
          <Table.Head>Path</Table.Head>
          <Table.Head>Status</Table.Head>
          <Table.Head>Match</Table.Head>
          <Table.Head>Issues</Table.Head>
          <Table.Head>Response time</Table.Head>
        </Table.Row>
      </Table.Header>
      <Table.Body>
        {#each filteredAnalyses as analysis (analysis.id)}
          {@const matchType = getMatchTypeDisplay(analysis.overallMatch)}
          {@const cellVariant = isCompatible(analysis.overallMatch) ? "muted" : "default"}
          {@const href = resolve(`compatibility/${analysis.id}`)}
          <Table.Row
            class="cursor-pointer"
            onclick={(e) => {
              if (e.target instanceof Element && e.target.closest("a")) return;
              goto(href);
            }}
          >
            <Table.Cell variant={cellVariant}>
              <a {href} class="hover:underline"
                >{formatDateTimeCompact(analysis.analysisTimestamp)}</a
              >
            </Table.Cell>
            <Table.Cell variant={cellVariant} class="font-mono">{analysis.requestMethod}</Table.Cell
            >
            <Table.Cell variant={cellVariant} class="max-w-md truncate font-mono"
              >{analysis.requestPath}</Table.Cell
            >
            <Table.Cell variant={cellVariant}>
              <span class="font-mono">{analysis.nightscoutStatusCode || "N/A"}</span>

              {#if analysis.nightscoutStatusCode !== analysis.nocturneStatusCode}
                <span class="text-destructive">≠</span>
                <span class="font-mono">
                  {analysis.nocturneStatusCode || "N/A"}
                </span>
              {/if}
            </Table.Cell>
            <Table.Cell variant={cellVariant}>
              <span class="px-2 py-1 text-xs font-semibold rounded-full {matchType.class}">
                {matchType.label}
              </span>
            </Table.Cell>
            <Table.Cell variant={cellVariant}>
              {#if (analysis.criticalDiscrepancyCount ?? 0) > 0}
                <span class="text-destructive font-semibold">
                  {analysis.criticalDiscrepancyCount} critical
                </span>
              {:else if (analysis.majorDiscrepancyCount ?? 0) > 0}
                <span class="text-warning font-semibold">
                  {analysis.majorDiscrepancyCount} major
                </span>
              {:else if (analysis.minorDiscrepancyCount ?? 0) > 0}
                <span class="text-info">
                  {analysis.minorDiscrepancyCount} minor
                </span>
              {:else}
                <span class="text-success">None</span>
              {/if}
            </Table.Cell>
            <Table.Cell variant={cellVariant} class="font-mono">
              <div class="flex gap-2">
                <span title="Nightscout">
                  NS: {formatElapsedMs(analysis.nightscoutResponseTimeMs || 0)}
                </span>
                <span title="Nocturne">
                  NC: {formatElapsedMs(analysis.nocturneResponseTimeMs || 0)}
                </span>
              </div>
            </Table.Cell>
          </Table.Row>
        {/each}
      </Table.Body>
    </Table.Root>
    {#if filteredAnalyses.length === 0}
      <!-- Outside the scrolling table, so the text wraps to the card's width. -->
      <EmptyState
        art="linked-rings"
        title="No analyses found"
        body="Make sure the compatibility proxy service is running and receiving traffic."
      />
    {/if}
  </Card.Root>
</div>
