<script lang="ts">
  /** Sortable list of flagged windows with an explainable, factual "why flagged" description. */
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import type { GlucoseCluster } from "#lib/api/index.js";
  import { bgRange, formatDateTimeCompact } from "#lib/utils/formatting.js";
  import { describeCluster } from "./format.svelte";
  import ConfidenceBadge from "./ConfidenceBadge.svelte";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";

  interface Props {
    clusters: GlucoseCluster[];
    onSelect?: (cluster: GlucoseCluster) => void;
  }

  let { clusters, onSelect }: Props = $props();

  const zone = getRecordZone();

  // DTO date fields are ISO strings at runtime despite their Date type; wrap before use.
  const startMs = (c: GlucoseCluster) => (c.start ? new Date(c.start).getTime() : 0);

  const sorted = $derived([...clusters].sort((a, b) => startMs(a) - startMs(b)));
</script>

{#if sorted.length === 0}
  <p class="py-6 text-center text-sm text-muted-foreground">
    No windows were flagged in this period.
  </p>
{:else}
  <Table.Root>
    <Table.Header>
      <Table.Row>
        <Table.Head>When</Table.Head>
        <Table.Head class="text-right">Duration</Table.Head>
        <Table.Head class="text-right">Range</Table.Head>
        <Table.Head>Confidence</Table.Head>
        <Table.Head>Why flagged</Table.Head>
      </Table.Row>
    </Table.Header>
    <Table.Body>
      {#each sorted as cluster, i (i)}
        <Table.Row class={onSelect ? "cursor-pointer" : ""} onclick={() => onSelect?.(cluster)}>
          <Table.Cell class="font-medium">
            {formatDateTimeCompact(cluster.start, zone.current)}
          </Table.Cell>
          <Table.Cell class="text-right tabular-nums">
            {cluster.durationMinutes == null ? "—" : formatMinutesDuration(cluster.durationMinutes)}
          </Table.Cell>
          <Table.Cell class="text-right tabular-nums">
            {cluster.minMgdl != null && cluster.maxMgdl != null
              ? bgRange(cluster.minMgdl, cluster.maxMgdl)
              : "—"}
          </Table.Cell>
          <Table.Cell>
            <ConfidenceBadge confidence={cluster.confidence} />
          </Table.Cell>
          <Table.Cell variant="muted">{describeCluster(cluster)}</Table.Cell>
        </Table.Row>
      {/each}
    </Table.Body>
  </Table.Root>
{/if}
