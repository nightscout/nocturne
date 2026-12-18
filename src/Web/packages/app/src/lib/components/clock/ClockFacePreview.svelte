<script lang="ts">
  import { untrack } from "svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  import ClockIcon from "@lucide/svelte/icons/clock";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { getById as getClockFaceById } from "#lib/api/generated/clockFaces.generated.remote.js";
  import { getClockFaceData } from "#lib/api/generated/clockFaceDatas.generated.remote.js";
  import ClockFaceRenderer from "#lib/components/clock/ClockFaceRenderer.svelte";
  import {
    faceReadsData,
    setClockFaceDataSource,
  } from "#lib/components/clock/clock-face-data.svelte.js";

  interface Props {
    /** Absent on a face the list returned without one, which has nothing to fetch. */
    faceId?: string;
  }

  const { faceId }: Props = $props();

  // One query per card, owned by the component that renders it; see RuleBuilderLeafEditor.
  const preview = untrack(() => (faceId ? getClockFaceById(faceId) : null));

  // The face's other values, read once for the thumbnail; its charts draw as outlines only.
  const values = $derived(
    faceId && faceReadsData(preview?.current?.config) ? getClockFaceData(faceId) : null
  );
  setClockFaceDataSource({
    get data() {
      return values?.current ?? null;
    },
    chart: null,
    predictions: null,
    chartError: null,
  });
</script>

{#if preview?.current?.config}
  <ClockFaceRenderer
    config={preview.current.config}
    scale={0.4}
    showCharts={false}
    class="h-full w-full"
  />
{:else if preview?.loading}
  <div class="flex h-full items-center justify-center bg-black">
    <Loader2 class="size-6 animate-spin text-muted-foreground" />
  </div>
{:else if preview?.error}
  <div class="flex h-full flex-col items-center justify-center gap-2 bg-muted px-3 text-center">
    <p class="text-xs text-muted-foreground">
      {remoteErrorMessage(preview.error, "Failed to load preview")}
    </p>
    <Button variant="outline" size="sm" onclick={() => void preview.refresh().catch(() => {})}>
      Retry
    </Button>
  </div>
{:else}
  <div class="flex h-full items-center justify-center bg-black">
    <ClockIcon class="size-6 text-muted-foreground" />
  </div>
{/if}
