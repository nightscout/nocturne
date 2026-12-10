<script lang="ts">
  import { curveStepAfter } from "d3-shape";

  type Point = { hour: number; low?: number; high?: number };
  type Series = {
    key: string;
    data?: Point[];
    value: Array<(d: Point) => number | undefined>;
    props?: { curve?: unknown; line?: Record<string, unknown> };
  };

  let {
    yDomain,
    annotations,
    series,
  }: {
    yDomain: [number, number];
    annotations: Array<{ label?: string }>;
    series: Series[];
  } = $props();

  const personal = $derived(series.filter((s) => s.key.startsWith("personal")));
</script>

<div data-testid="agp-chart" data-y-max={yDomain[1]}>
  {#each annotations as annotation, i (i)}
    {#if annotation.label}<span>{annotation.label}</span>{/if}
  {/each}
  {#each personal as s (s.key)}
    <div
      data-testid="series-{s.key}"
      data-step={s.props?.curve === curveStepAfter}
      data-dash={s.props?.line?.["stroke-dasharray"]}
    >
      {#each s.data ?? [] as d (d.hour)}
        <span data-testid="{s.key}-{d.hour}">{s.value[0](d)}</span>
      {/each}
    </div>
  {/each}
</div>
