<script lang="ts">
  import { tick, type Snippet } from "svelte";
  import { Key } from "@nocturne/ui/keys";
  import { useModifierKey } from "@nocturne/ui/modifier-key";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { browser } from "$app/env";
  import { page } from "$app/state";
  import { toast } from "svelte-sonner";
  import { useSubmission, useToastSubmission } from "#lib/forms/index.js";
  import X from "@lucide/svelte/icons/x";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { Button } from "#lib/components/ui/button/index.js";
  import { StateHistory } from "runed";
  import {
    clockGlucoseSourceOf,
    getRealtimeStore,
    setClockGlucoseSource,
  } from "#lib/stores/realtime-store.svelte.js";
  import { summaryReads } from "#lib/stores/current-glucose-status.svelte.js";
  import { getDefinitions } from "#lib/api/generated/trackers.generated.remote.js";
  import { getByIdForEdit as getClockFaceById } from "#lib/api/clockfaces.remote.js";
  import {
    getStarter as getStarterClockFace,
    list as listClockFaces,
    update as updateClockFace,
  } from "#lib/api/generated/clockFaces.generated.remote.js";
  import {
    getClockFaceParts,
    previewClockFaceChart,
    previewClockFaceData,
  } from "#lib/api/generated/clockFaceDatas.generated.remote.js";
  import { getChartOptions } from "#lib/api/generated/metadatas.generated.remote.js";
  import { toPredictionData } from "#lib/api/prediction-data.js";
  import { transformChartData } from "@nocturne/charts/core";
  import { chartReadError } from "#lib/components/dashboard/glucose-chart/engine/chart-read-error.svelte.js";
  import {
    canAdd,
    chartShapeOf,
    dataShapeOf,
    faceDrawsChart,
    faceReadsData,
    setClockFaceDataSource,
  } from "#lib/components/clock/clock-face-data.svelte.js";
  import ClockFaceRenderer from "#lib/components/clock/ClockFaceRenderer.svelte";
  import ClockScreenSetupDialog from "#lib/components/clock/ClockScreenSetupDialog.svelte";
  import UnsavedGuard from "#lib/components/shared/UnsavedGuard.svelte";
  import type { ClockElement, ClockSettings, TrackerDefinitionDto } from "#lib/api/index.js";
  import { createCopyFeedback } from "#lib/hooks/copy-feedback.svelte.js";

  // Clock builder imports
  import {
    type ClockElementType,
    type InternalElement,
    type InternalConfig,
    type DragState,
    initializeInternalConfig,
    toApiConfig,
    createInternalElement,
    createInternalRow,
    elementPlace,
    isBackgroundChart,
    moveElement,
    type MoveDirection,
    backgroundImageUrl,
    isTrackerHiddenNow,
    isChartFeatureKey,
  } from "#lib/clock-builder/index.js";
  import {
    backgroundImageRefused,
    canvasElementName,
    newClockName,
  } from "#lib/clock-builder/labels.svelte.js";

  import {
    AddElementMenu,
    ClockBuilderHeader,
    ClockPreviewDialog,
    DisplaySettings,
    DropZone,
    ElementInspector,
  } from "#lib/components/clock-builder/index.js";
  import { fresh } from "#lib/api/fresh-query.js";
  import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";

  // State
  let config = $state<InternalConfig>({ rows: [], settings: {} });
  let clockName = $state(newClockName());
  const save = useToastSubmission("Could not save the clock. Try again.");
  const linkSave = useSubmission({ fallback: "The clock is not saved." });
  let linkSaving = $state(false);
  /** The face's link, shown for the member to copy when the browser refused to copy it. */
  let manualLink = $state<string | null>(null);
  /** The name and layout as last loaded or saved, to tell the edits not yet saved. */
  let savedState = $state<string | null>(null);
  const savedSettings = $derived<ClockSettings | undefined>(
    savedState === null ? undefined : JSON.parse(savedState).config.settings
  );
  let previewOpen = $state(false);
  let setupOpen = $state(false);
  const modifierKey = useModifierKey();
  let loading = $state(true);
  let selectedElementId = $state<string | null>(null);
  let addMenuOpen = $state<"top" | "bottom" | null>(null);
  let settingsOpen = $state(false);
  const copy = createCopyFeedback();

  // Get ID from route params
  const clockFaceId = $derived(page.params.id);

  // Drag state
  let draggedElement = $state<DragState | null>(null);
  let dragOverRowIndex = $state<number | null>(null);

  // Undo/redo history - tracks config state changes
  const history = new StateHistory(
    () => JSON.stringify(config),
    (serialized) => {
      config = JSON.parse(serialized);
    }
  );

  // The editor draws the face with the reading it would show now, from the realtime store.
  const realtimeStore = getRealtimeStore();
  const glucose = clockGlucoseSourceOf(realtimeStore, summaryReads);
  setClockGlucoseSource(glucose);

  // Tracker definitions
  const definitionsQuery = getDefinitions({});
  const trackerDefinitions = $derived<TrackerDefinitionDto[]>(definitionsQuery.current ?? []);

  // What the editor may add: a part it may not is disabled with the reason, not refused on save.
  const partsQuery = getClockFaceParts();
  const parts = $derived(partsQuery.current);
  const optionsQuery = getChartOptions();
  const options = $derived(optionsQuery.current);

  // What the face's IOB, COB, basal, forecast, summary and tracker elements would show, read as
  // the editor may read it; refreshed while the face is being edited.
  const previewConfig = $derived(toApiConfig(config));
  const previewQuery = $derived(
    faceReadsData(previewConfig) ? previewClockFaceData(dataShapeOf(previewConfig)) : null
  );
  const previewData = $derived(previewQuery?.current ?? null);
  refreshOnVisible(
    () => void previewQuery?.refresh(),
    60_000,
    () => previewQuery !== null
  );

  // The chart window the face's charts would draw, read the same way.
  const chartQuery = $derived(
    parts && faceDrawsChart(previewConfig)
      ? previewClockFaceChart(chartShapeOf(previewConfig, parts))
      : null
  );
  const chartRead = $derived(chartQuery?.current ?? null);
  const previewChart = $derived(chartRead?.chart ? transformChartData(chartRead.chart) : null);
  const previewPredictions = $derived(
    chartRead?.predictions ? toPredictionData(chartRead.predictions) : null
  );
  refreshOnVisible(
    () => void chartQuery?.refresh(),
    60_000,
    () => chartQuery !== null
  );
  const chartError = $derived(chartQuery?.error ? chartReadError(chartQuery.error) : null);
  setClockFaceDataSource({
    get data() {
      return previewData;
    },
    get chart() {
      return previewChart;
    },
    get predictions() {
      return previewPredictions;
    },
    get chartError() {
      return chartError;
    },
  });

  const dirty = $derived(
    savedState !== null && JSON.stringify({ name: clockName, config: previewConfig }) !== savedState
  );

  // Whether a screen is showing this face, refreshed as it changes without any action here.
  const facesQuery = listClockFaces();
  const screen = $derived(facesQuery.current?.find((face) => face.id === clockFaceId)?.screen);
  refreshOnVisible(() => void facesQuery.refresh(), 60_000);

  // Keyboard shortcuts for undo/redo
  function handleKeydown(e: KeyboardEvent) {
    if (
      previewOpen ||
      e.target instanceof HTMLInputElement ||
      e.target instanceof HTMLTextAreaElement
    ) {
      return;
    }

    const modifierHeld = modifierKey.isMac ? e.metaKey : e.ctrlKey;

    if (modifierHeld && e.key === Key.Z && !e.shiftKey) {
      e.preventDefault();
      if (history.canUndo) history.undo();
    } else if (
      (modifierHeld && e.key === Key.Z && e.shiftKey) ||
      (modifierHeld && e.key === Key.Y)
    ) {
      e.preventDefault();
      if (history.canRedo) history.redo();
    }
  }

  // Selected element
  const selectedElement = $derived.by(() => {
    if (!selectedElementId) return null;
    for (let rowIndex = 0; rowIndex < config.rows.length; rowIndex++) {
      const element = config.rows[rowIndex].elements.find((e) => e._id === selectedElementId);
      if (element) return { element, rowIndex };
    }
    return null;
  });

  // Element operations
  function addElement(type: ClockElementType, position: "top" | "bottom") {
    const internalElement = createInternalElement(type);
    if (type === "chart") {
      // A new chart starts with only the tracks its editor may add.
      const refused = Object.entries(options?.chartDefaults ?? {}).filter(
        ([feature, on]) =>
          on === true && isChartFeatureKey(feature) && !canAdd(parts, "chart", feature)
      );
      if (refused.length > 0) {
        internalElement.chartConfig = Object.fromEntries(
          refused.map(([feature]) => [feature, false])
        );
      }
    }
    if (config.rows.length === 0) {
      config.rows = [createInternalRow([internalElement])];
    } else if (position === "top") {
      config.rows[0].elements = [internalElement, ...config.rows[0].elements];
    } else {
      config.rows[config.rows.length - 1].elements = [
        ...config.rows[config.rows.length - 1].elements,
        internalElement,
      ];
    }
    selectedElementId = internalElement._id;
    addMenuOpen = null;
    void focusElement(internalElement._id);
  }

  const ARROW_MOVES: Partial<Record<string, MoveDirection>> = {
    [Key.ArrowLeft]: "left",
    [Key.ArrowRight]: "right",
    [Key.ArrowUp]: "up",
    [Key.ArrowDown]: "down",
  };

  /** Says where a keyboard move put the element, for a person who cannot see the canvas. */
  let moveStatus = $state("");

  /** The canvas draws its elements by place, so focus stays on the place unless it is moved along. */
  async function focusElement(elementId: string | undefined) {
    await tick();
    const target = elementId
      ? document.querySelector(`[data-element-id="${CSS.escape(elementId)}"]`)
      : document.querySelector("[data-add-element='bottom']");
    if (target instanceof HTMLElement) target.focus();
  }

  function handleElementKeydown(e: KeyboardEvent, element: InternalElement) {
    if (selectedElementId !== element._id || e.ctrlKey || e.metaKey || e.altKey || e.shiftKey) {
      return;
    }
    if (e.key === Key.Delete || e.key === Key.Backspace) {
      e.preventDefault();
      const rowIndex = config.rows.findIndex((row) =>
        row.elements.some((other) => other._id === element._id)
      );
      removeElement(rowIndex, element._id);
      return;
    }
    const direction = ARROW_MOVES[e.key];
    if (!direction) return;
    e.preventDefault();
    const moved = moveElement(config.rows, element._id, direction);
    if (!moved) return;
    config.rows = moved;
    const place = elementPlace(moved, element._id);
    if (place) moveStatus = `Row ${place.row + 1}, position ${place.position + 1}.`;
    void focusElement(element._id);
  }

  /** The element that takes the focus of one that goes: the next one on the canvas, else the last. */
  function neighborOf(elementId: string): string | undefined {
    const ids = config.rows
      .flatMap((row) => row.elements)
      .filter((element) => !isBackgroundChart(element))
      .map((element) => element._id);
    const at = ids.indexOf(elementId);
    return at < 0 ? ids.at(-1) : (ids[at + 1] ?? ids[at - 1]);
  }

  function removeElement(rowIndex: number, elementId: string) {
    void focusElement(neighborOf(elementId));
    config.rows[rowIndex].elements = config.rows[rowIndex].elements.filter(
      (e) => e._id !== elementId
    );
    if (config.rows[rowIndex].elements.length === 0 && config.rows.length > 1) {
      config.rows = config.rows.filter((_, i) => i !== rowIndex);
    }
    if (selectedElementId === elementId) selectedElementId = null;
  }

  function updateElement(rowIndex: number, elementId: string, updates: Partial<ClockElement>) {
    config.rows[rowIndex].elements = config.rows[rowIndex].elements.map((el) =>
      el._id === elementId ? { ...el, ...updates } : el
    );
  }

  function updateStyle(rowIndex: number, elementId: string, styleUpdates: Record<string, unknown>) {
    const row = config.rows[rowIndex];
    const element = row.elements.find((e) => e._id === elementId);
    if (!element) return;

    updateElement(rowIndex, elementId, {
      style: { ...element.style, ...styleUpdates },
    });
  }

  function updateCustomStyle(rowIndex: number, elementId: string, key: string, value: string) {
    const row = config.rows[rowIndex];
    const element = row.elements.find((e) => e._id === elementId);
    if (!element) return;

    const custom = { ...(element.style?.custom || {}), [key]: value };
    updateStyle(rowIndex, elementId, { custom });
  }

  function removeCustomStyle(rowIndex: number, elementId: string, key: string) {
    const row = config.rows[rowIndex];
    const element = row.elements.find((e) => e._id === elementId);
    if (!element) return;

    const custom = { ...(element.style?.custom || {}) };
    delete custom[key];
    updateStyle(rowIndex, elementId, {
      custom: Object.keys(custom).length > 0 ? custom : undefined,
    });
  }

  // Drag and drop handlers
  function handleDragStart(
    e: DragEvent,
    rowIndex: number,
    elementIndex: number,
    element: InternalElement
  ) {
    draggedElement = { rowIndex, elementIndex, element };
    if (e.dataTransfer) {
      e.dataTransfer.effectAllowed = "move";
      e.dataTransfer.setData("text/plain", element._id);
    }
  }

  function handleDragOver(e: DragEvent, rowIndex: number) {
    e.preventDefault();
    if (e.dataTransfer) e.dataTransfer.dropEffect = "move";
    dragOverRowIndex = rowIndex;
  }

  function handleDragLeave() {
    dragOverRowIndex = null;
  }

  function handleDropNewRowTop(e: DragEvent) {
    e.preventDefault();
    if (!draggedElement) return;
    const { rowIndex: sourceRowIndex, elementIndex: sourceElementIndex, element } = draggedElement;
    config.rows[sourceRowIndex].elements = config.rows[sourceRowIndex].elements.filter(
      (_, i) => i !== sourceElementIndex
    );
    const newRow = createInternalRow([element]);
    config.rows = [newRow, ...config.rows];
    const adjustedSourceIndex = sourceRowIndex + 1;
    if (config.rows[adjustedSourceIndex].elements.length === 0 && config.rows.length > 1) {
      config.rows = config.rows.filter((_, i) => i !== adjustedSourceIndex);
    }
    draggedElement = null;
    dragOverRowIndex = null;
  }

  function handleDropNewRowBottom(e: DragEvent) {
    e.preventDefault();
    if (!draggedElement) return;
    const { rowIndex: sourceRowIndex, elementIndex: sourceElementIndex, element } = draggedElement;
    config.rows[sourceRowIndex].elements = config.rows[sourceRowIndex].elements.filter(
      (_, i) => i !== sourceElementIndex
    );
    const newRow = createInternalRow([element]);
    config.rows = [...config.rows, newRow];
    if (config.rows[sourceRowIndex].elements.length === 0 && config.rows.length > 1) {
      config.rows = config.rows.filter((_, i) => i !== sourceRowIndex);
    }
    draggedElement = null;
    dragOverRowIndex = null;
  }

  function handleDrop(e: DragEvent, targetRowIndex: number) {
    e.preventDefault();
    if (!draggedElement) return;
    const { rowIndex: sourceRowIndex, elementIndex: sourceElementIndex, element } = draggedElement;
    config.rows[sourceRowIndex].elements = config.rows[sourceRowIndex].elements.filter(
      (_, i) => i !== sourceElementIndex
    );
    config.rows[targetRowIndex].elements = [...config.rows[targetRowIndex].elements, element];
    if (config.rows[sourceRowIndex].elements.length === 0 && config.rows.length > 1) {
      config.rows = config.rows.filter((_, i) => i !== sourceRowIndex);
    }
    draggedElement = null;
    dragOverRowIndex = null;
  }

  function handleDragEnd() {
    draggedElement = null;
    dragOverRowIndex = null;
  }

  // Recorded in the history like any other edit, so Undo brings the layout back.
  async function resetToDefault() {
    try {
      config = initializeInternalConfig(await fresh(getStarterClockFace()));
    } catch (err) {
      toast.error(remoteErrorMessage(err, "Could not reset the clock. Try again."));
      return;
    }
    selectedElementId = null;
  }

  // Load clock face from route param on mount
  $effect(() => {
    if (!browser || !clockFaceId) return;
    // Deferred so this effect does not track what the load reads.
    const id = clockFaceId;
    queueMicrotask(() => loadClockFace(id));
  });

  async function loadClockFace(id: string) {
    loading = true;
    try {
      const clockFace = await fresh(getClockFaceById(id));
      clockName = clockFace.name ?? newClockName();
      if (clockFace.config) {
        config = initializeInternalConfig(clockFace.config);
      }
      savedState = JSON.stringify({ name: clockName, config: toApiConfig(config) });
      history.clear();
    } catch (err) {
      console.error("Failed to load clock face:", err);
      toast.error(remoteErrorMessage(err, "Could not load the clock. Try again."));
      goto(resolve("clock"));
    } finally {
      loading = false;
    }
  }

  async function persist(id: string) {
    const request = { name: clockName, config: toApiConfig(config) };
    await updateClockFace({ id, request });
    savedState = JSON.stringify(request);
  }

  /** Refuses an image address the API would refuse, beside the field that holds it. */
  function imageRefused(): boolean {
    if (!config.settings.backgroundImage || backgroundImageUrl(config.settings)) return false;
    settingsOpen = true;
    toast.error(backgroundImageRefused());
    return true;
  }

  async function saveForLink(id: string): Promise<boolean> {
    linkSaving = true;
    try {
      return await linkSave.run(async () => {
        await persist(id);
        return true;
      });
    } finally {
      linkSaving = false;
    }
  }

  // Saves first, for the reason at `copyLabel` in `ClockBuilderHeader`. The copy starts in the
  // click with the link still to come, so the save cannot outlast the click's permission to copy.
  async function copyLink() {
    if (!clockFaceId || imageRefused()) return;
    const id = clockFaceId;
    const link = `${window.location.origin}/clock/${id}`;
    manualLink = null;
    const saved = dirty ? saveForLink(id) : Promise.resolve(true);
    const copied = await copy.copyDeferred(
      saved.then((ok) => (ok ? link : Promise.reject(new Error("The clock is not saved."))))
    );
    if (!(await saved)) {
      toast.error("Link not copied", { description: linkSave.error ?? undefined });
      return;
    }
    if (!copied) {
      manualLink = link;
      return;
    }
    toast.success(
      "Link copied. Anyone with this link can see live glucose readings, with no sign-in."
    );
  }

  // The device opens the saved face, and the sheet describes what it shows.
  async function openScreenSetup() {
    if (!clockFaceId || imageRefused()) return;
    if (dirty && !(await saveForLink(clockFaceId))) {
      toast.error("The screen setup did not open", { description: linkSave.error ?? undefined });
      return;
    }
    setupOpen = true;
  }

  async function saveConfiguration() {
    if (!browser || !clockFaceId || imageRefused()) return;
    const id = clockFaceId;
    await save.run(async () => {
      await persist(id);
      toast.success("Clock saved");
    });
  }
</script>

<svelte:window onkeydown={handleKeydown} />
<svelte:head>
  <title>Edit clock - Nocturne</title>
</svelte:head>

{#snippet removeButton(rowIndex: number, elementId: string, offset: string)}
  <div class="absolute z-10 {offset}">
    <Button
      variant="destructive"
      size="icon-2xs"
      onclick={(e) => {
        e.stopPropagation();
        removeElement(rowIndex, elementId);
      }}
      aria-label="Remove element"
    >
      <X />
    </Button>
  </div>
{/snippet}

{#snippet editElement(rowIndex: number, elementIndex: number, content: Snippet)}
  {@const element = config.rows[rowIndex].elements[elementIndex]}
  {@const hiddenNow = isTrackerHiddenNow(element, previewData, realtimeStore.now)}
  <div class="relative">
    <!-- eslint-disable-next-line no-restricted-syntax -- draggable element on the clock canvas -->
    <button
      type="button"
      draggable="true"
      ondragstart={(e) => handleDragStart(e, rowIndex, elementIndex, element)}
      ondragend={handleDragEnd}
      class="relative cursor-grab rounded px-1 transition-all active:cursor-grabbing {selectedElementId ===
      element._id
        ? hiddenNow
          ? 'border-2 border-dashed border-primary/60 system-mark'
          : 'ring-2 ring-primary ring-offset-2 ring-offset-black system-mark'
        : hiddenNow
          ? 'border border-dashed border-transparent hover:border-white/40'
          : 'hover:ring-1 hover:ring-white/30'}"
      aria-label={canvasElementName(element)}
      aria-pressed={selectedElementId === element._id}
      data-element-id={element._id}
      onclick={(e) => {
        selectedElementId = element._id;
        // Safari does not focus a button that is clicked, and the keys work on the focused one.
        e.currentTarget.focus();
      }}
      onkeydown={(e) => handleElementKeydown(e, element)}
    >
      {@render content()}
    </button>
    {#if selectedElementId === element._id}
      {@render removeButton(rowIndex, element._id, "-right-5 -top-5")}
    {/if}
  </div>
{/snippet}

{#snippet editRow(rowIndex: number, content: Snippet)}
  <div
    class="group flex min-h-[40px] items-center gap-2 rounded-lg px-2 py-1 transition-colors {dragOverRowIndex ===
    rowIndex
      ? 'bg-primary/20 ring-2 ring-primary drop-mark'
      : 'hover:bg-white/5'}"
    ondragover={(e) => handleDragOver(e, rowIndex)}
    ondragleave={handleDragLeave}
    ondrop={(e) => handleDrop(e, rowIndex)}
    role="group"
    aria-label="Row {rowIndex + 1}"
  >
    {@render content()}
    {#if config.rows[rowIndex].elements.filter((e) => !isBackgroundChart(e)).length === 0}
      <span class="text-sm text-white/70">Drop elements here</span>
    {/if}
  </div>
{/snippet}

{#snippet editBackgroundChart(rowIndex: number, elementIndex: number)}
  {@const element = config.rows[rowIndex].elements[elementIndex]}
  <!-- eslint-disable-next-line no-restricted-syntax -- element selector on the clock canvas -->
  <button
    type="button"
    class="rounded bg-black/50 px-2 py-1 text-xs text-white/70 transition-all hover:bg-black/70 hover:text-white {selectedElementId ===
    element._id
      ? 'ring-2 ring-primary system-mark'
      : ''}"
    aria-pressed={selectedElementId === element._id}
    data-element-id={element._id}
    onclick={(e) => {
      selectedElementId = element._id;
      e.currentTarget.focus();
    }}
    onkeydown={(e) => handleElementKeydown(e, element)}
  >
    Background chart
  </button>

  {#if selectedElementId === element._id}
    <!-- Nearer, as this button is at the canvas's top edge, which cuts off what is above it. -->
    {@render removeButton(rowIndex, element._id, "-right-2 -top-2")}
  {/if}
{/snippet}

{#snippet addAbove()}
  {#if draggedElement}
    <DropZone
      position="top"
      isActive={dragOverRowIndex === -1}
      onDragOver={(e) => {
        e.preventDefault();
        dragOverRowIndex = -1;
      }}
      onDragLeave={handleDragLeave}
      onDrop={handleDropNewRowTop}
    />
  {:else}
    <AddElementMenu
      position="top"
      open={addMenuOpen === "top"}
      onOpenChange={(open) => (addMenuOpen = open ? "top" : null)}
      {parts}
      chartOptionsReady={options !== undefined}
      chartOptionsFailed={optionsQuery.error != null}
      onAddElement={addElement}
    />
  {/if}
{/snippet}

{#snippet addBelow()}
  {#if draggedElement}
    <DropZone
      position="bottom"
      isActive={dragOverRowIndex === -2}
      onDragOver={(e) => {
        e.preventDefault();
        dragOverRowIndex = -2;
      }}
      onDragLeave={handleDragLeave}
      onDrop={handleDropNewRowBottom}
    />
  {:else}
    <AddElementMenu
      position="bottom"
      open={addMenuOpen === "bottom"}
      onOpenChange={(open) => (addMenuOpen = open ? "bottom" : null)}
      {parts}
      chartOptionsReady={options !== undefined}
      chartOptionsFailed={optionsQuery.error != null}
      onAddElement={addElement}
    />
  {/if}
{/snippet}

<UnsavedGuard {dirty} />
<span role="status" class="sr-only">{moveStatus}</span>

<ClockPreviewDialog
  open={previewOpen}
  onOpenChange={(open) => (previewOpen = open)}
  config={previewConfig}
/>

{#if clockFaceId}
  <ClockScreenSetupDialog
    open={setupOpen}
    onOpenChange={(open) => (setupOpen = open)}
    faceId={clockFaceId}
    faceName={clockName}
    settings={config.settings}
    {parts}
    partsFailed={!!partsQuery.error}
  />
{/if}

{#if loading}
  <div class="flex min-h-dvh items-center justify-center bg-background">
    <Loader2 class="size-12 animate-spin text-muted-foreground" />
  </div>
{:else}
  <div class="@container flex min-h-dvh flex-col bg-background text-foreground">
    <ClockBuilderHeader
      {clockName}
      {screen}
      {dirty}
      saving={save.busy || linkSaving}
      saved={save.saved}
      canUndo={history.canUndo}
      canRedo={history.canRedo}
      onNameChange={(name) => (clockName = name)}
      onUndo={() => history.undo()}
      onRedo={() => history.redo()}
      onCopyLink={copyLink}
      onSetUpScreen={openScreenSetup}
      {manualLink}
      onDismissManualLink={() => (manualLink = null)}
      onSave={saveConfiguration}
      onPreview={() => (previewOpen = true)}
    >
      <DisplaySettings
        settings={config.settings}
        open={settingsOpen}
        onOpenChange={(open) => (settingsOpen = open)}
        onSettingsChange={(settings) => (config.settings = settings)}
        onReset={resetToDefault}
        {parts}
        {savedSettings}
      />
    </ClockBuilderHeader>

    <div class="flex min-w-0 flex-1 overflow-hidden @max-2xl:flex-col">
      <div class="relative flex min-w-0 flex-1 flex-col overflow-hidden @max-2xl:min-h-96">
        <div
          class="absolute inset-4 overflow-auto rounded-xl border-2 border-dashed border-muted-foreground/30"
        >
          <ClockFaceRenderer
            {config}
            editor={{
              row: editRow,
              element: editElement,
              backgroundChart: editBackgroundChart,
              above: addAbove,
              below: addBelow,
            }}
          />
        </div>
      </div>

      <!-- Element Inspector Sidebar -->
      {#if selectedElement}
        {@const { element, rowIndex } = selectedElement}
        <ElementInspector
          {element}
          {trackerDefinitions}
          {parts}
          {options}
          onClose={() => (selectedElementId = null)}
          onRemove={() => removeElement(rowIndex, element._id)}
          onUpdateElement={(updates) => updateElement(rowIndex, element._id, updates)}
          onUpdateStyle={(styleUpdates) => updateStyle(rowIndex, element._id, styleUpdates)}
          onUpdateCustomStyle={(key, value) => updateCustomStyle(rowIndex, element._id, key, value)}
          onRemoveCustomStyle={(key) => removeCustomStyle(rowIndex, element._id, key)}
        />
      {/if}
    </div>
  </div>
{/if}
