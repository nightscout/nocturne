<!--
  The dots of a line for the runs too short to see.
-->
<script lang="ts">
  import { Circle } from "layerchart";
  import { LONE_DOT_RADIUS, loneRunMarks } from "../layered/layered-layout.js";
  import type { ReportField, ReportRow } from "../types.js";

  interface Props {
    rows: readonly ReportRow[];
    xName: string;
    field: ReportField;
    x: (raw: number) => number;
    y: (value: number) => number;
    ink: string;
  }

  let { rows, xName, field, x, y, ink }: Props = $props();
</script>

{#each loneRunMarks(rows, xName, field, x, y) as dot (dot.key)}
  <Circle
    cx={dot.cx}
    cy={dot.cy}
    r={LONE_DOT_RADIUS}
    fill={ink}
    data-testid="report-lone-reading"
  />
{/each}
