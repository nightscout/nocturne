<script lang="ts">
  // Mounts the live renderer with its sources in context, the way the public clock route does,
  // so the assertions cover the renderer the anonymous viewer gets.
  import type { Snippet } from "svelte";
  import type { ClockFaceConfig } from "#lib/api/index.js";
  import {
    setClockGlucoseSource,
    type ClockGlucoseSource,
  } from "#lib/stores/realtime-store.svelte.js";
  import { setClockFaceDataSource, type ClockFaceDataSource } from "./clock-face-data.svelte";
  import ClockFaceRenderer from "./ClockFaceRenderer.svelte";

  interface Props {
    config: ClockFaceConfig;
    glucose: ClockGlucoseSource;
    faceData?: ClockFaceDataSource;
    showCharts?: boolean;
    /** Mounts it as the editor does, with stand-in controls around each row and element. */
    editing?: boolean;
    screensaver?: boolean;
    announce?: boolean;
    /** Sizes the face, as the screen around it does. */
    faceClass?: string;
  }

  let {
    config,
    glucose,
    faceData,
    showCharts = false,
    editing = false,
    screensaver = false,
    announce = false,
    faceClass = "",
  }: Props = $props();

  // svelte-ignore state_referenced_locally
  setClockGlucoseSource(glucose);
  // svelte-ignore state_referenced_locally
  if (faceData) setClockFaceDataSource(faceData);
</script>

{#snippet row(_rowIndex: number, content: Snippet)}
  <div data-testid="edit-row">{@render content()}</div>
{/snippet}

{#snippet element(_rowIndex: number, _elementIndex: number, content: Snippet)}
  <div data-testid="edit-element">{@render content()}</div>
{/snippet}

{#snippet backgroundChart()}
  <span data-testid="edit-background-chart">Background chart</span>
{/snippet}

{#snippet above()}
  <span data-testid="edit-above"></span>
{/snippet}

{#snippet below()}
  <span data-testid="edit-below"></span>
{/snippet}

<ClockFaceRenderer
  {config}
  {showCharts}
  {screensaver}
  {announce}
  class={faceClass}
  editor={editing ? { row, element, backgroundChart, above, below } : undefined}
/>
