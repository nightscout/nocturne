<script lang="ts">
  import { Key } from "@nocturne/ui/keys";
  import { useModifierKey } from "@nocturne/ui/modifier-key";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { browser } from "$app/env";
  import { page } from "$app/state";
  import { toast } from "svelte-sonner";
  import { useToastSubmission } from "#lib/forms/index.js";
  import X from "@lucide/svelte/icons/x";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { Button } from "#lib/components/ui/button/index.js";
  import { StateHistory } from "runed";
  import {
    clockGlucoseSourceOf,
    getRealtimeStore,
  } from "#lib/stores/realtime-store.svelte.js";
  import { getDefinitions } from "#lib/api/generated/trackers.generated.remote.js";
  import { getByIdForEdit as getClockFaceById } from "#lib/api/clockfaces.remote.js";
  import {
    getStarter as getStarterClockFace,
    list as listClockFaces,
    update as updateClockFace,
  } from "#lib/api/generated/clockFaces.generated.remote.js";
  import {
    getClockFaceParts,
    previewClockFaceData,
  } from "#lib/api/generated/clockFaceDatas.generated.remote.js";
  import { faceUnits } from "#lib/components/clock/element-value.js";
  import {
    dataShapeOf,
    faceReadsData,
    canAdd,
  } from "#lib/components/clock/clock-face-data.svelte.js";
  import GlucoseChartCard from "#lib/components/dashboard/glucose-chart/GlucoseChartCard.svelte";
  import type { ClockElement, TrackerDefinitionDto } from "#lib/api/index.js";
  import { createCopyFeedback } from "#lib/hooks/copy-feedback.svelte.js";

  // Clock builder imports
  import {
    type ClockElementType,
    type InternalElement,
    type InternalRow,
    type InternalConfig,
    type DragState,
    initializeInternalConfig,
    toApiConfig,
    createInternalElement,
    createInternalRow,
    clockBackgroundStyle,
    isTrackerHiddenNow,
  } from "#lib/clock-builder/index.js";

  import {
    AddElementMenu,
    ClockBuilderHeader,
    ClockElementPreview,
    DisplaySettings,
    DropZone,
    ElementInspector,
  } from "#lib/components/clock-builder/index.js";
  import { fresh } from "#lib/api/fresh-query.js";

  // State
  let config = $state<InternalConfig>({ rows: [], settings: {} });
  let clockName = $state("My clock face");
  const save = useToastSubmission("Failed to save clock face");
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

  // Realtime store for live preview
  const glucose = clockGlucoseSourceOf(getRealtimeStore());
  const currentBG = $derived(glucose.currentBG);

  // Tracker definitions
  const definitionsQuery = getDefinitions({});
  const trackerDefinitions = $derived<TrackerDefinitionDto[]>(
    definitionsQuery.current ?? [],
  );

  // What the face's IOB, COB, basal, forecast, summary and tracker elements would show, read as
  // the editor may read it; refreshed while the face is being edited.
  const previewConfig = $derived(toApiConfig(config));
  const previewQuery = $derived(
    faceReadsData(previewConfig) ? previewClockFaceData(dataShapeOf(previewConfig)) : null
  );
  const previewData = $derived(previewQuery?.current ?? null);
  $effect(() => {
    const query = previewQuery;
    if (!browser || !query) return;
    const interval = setInterval(() => void query.refresh(), 60_000);
    return () => clearInterval(interval);
  });

  // Whether a screen is showing this face, refreshed as it changes without any action here.
  const facesQuery = listClockFaces();
  const screen = $derived(facesQuery.current?.find((face) => face.id === clockFaceId)?.screen);
  $effect(() => {
    if (!browser) return;
    const interval = setInterval(() => void facesQuery.refresh(), 60_000);
    return () => clearInterval(interval);
  });

  // What the editor may add: a part it may not is disabled with the reason, not refused on save.
  const partsQuery = getClockFaceParts();
  const parts = $derived(partsQuery.current);

  // Time for preview
  let currentTime = $state(new Date());
  $effect(() => {
    if (!browser) return;
    const interval = setInterval(() => {
      currentTime = new Date();
    }, 1000);
    return () => clearInterval(interval);
  });

  // Keyboard shortcuts for undo/redo
  function handleKeydown(e: KeyboardEvent) {
    if (
      e.target instanceof HTMLInputElement ||
      e.target instanceof HTMLTextAreaElement
    ) {
      return;
    }

    const modifierHeld = modifierKey.isMac ? e.metaKey : e.ctrlKey;

    if (modifierHeld && e.key === Key.Z && !e.shiftKey) {
      e.preventDefault();
      if (history.canUndo) history.undo();
    } else if (modifierHeld && e.key === Key.Z && e.shiftKey || modifierHeld && e.key === Key.Y) {
      e.preventDefault();
      if (history.canRedo) history.redo();
    }
  }

  // Computed styles
  const hasBackgroundImage = $derived(!!config.settings?.backgroundImage);
  const previewBgStyle = $derived(
    clockBackgroundStyle(config.settings, currentBG, "#0a0a0a", glucose.thresholds)
  );
  const overlayOpacity = $derived(
    hasBackgroundImage
    ? (100 - (config.settings?.backgroundOpacity ?? 100)) / 100
      : 0
  );

  // Background chart element
  const backgroundChart = $derived.by(() => {
    for (const row of config.rows) {
      for (const element of row.elements) {
        if (element.type === "chart" && element.chartConfig?.asBackground) {
          return element;
        }
      }
    }
    return null;
  });

  // Selected element
  const selectedElement = $derived.by(() => {
    if (!selectedElementId) return null;
    for (let rowIndex = 0; rowIndex < config.rows.length; rowIndex++) {
      const element = config.rows[rowIndex].elements.find(
        (e) => e._id === selectedElementId
      );
      if (element) return { element, rowIndex };
    }
    return null;
  });

  // Element operations
  function addElement(type: ClockElementType, position: "top" | "bottom") {
    const internalElement = createInternalElement(type);
    if (internalElement.chartConfig) {
      // A new chart starts with only the tracks its editor may add.
      for (const feature of ["showBolus", "showCarbs"] as const) {
        if (!canAdd(parts, "chart", feature)) internalElement.chartConfig[feature] = false;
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
  }

  function removeElement(rowIndex: number, elementId: string) {
    config.rows[rowIndex].elements = config.rows[rowIndex].elements.filter(
      (e) => e._id !== elementId
    );
    if (config.rows[rowIndex].elements.length === 0 && config.rows.length > 1) {
      config.rows = config.rows.filter((_, i) => i !== rowIndex);
    }
    if (selectedElementId === elementId) selectedElementId = null;
  }

  function updateElement(
    rowIndex: number,
    elementId: string,
    updates: Partial<ClockElement>
  ) {
    config.rows[rowIndex].elements = config.rows[rowIndex].elements.map((el) =>
      el._id === elementId ? { ...el, ...updates } : el
    );
  }

  function updateStyle(
    rowIndex: number,
    elementId: string,
    styleUpdates: Record<string, unknown>
  ) {
    const row = config.rows[rowIndex];
    const element = row.elements.find((e) => e._id === elementId);
    if (!element) return;

    updateElement(rowIndex, elementId, {
      style: { ...element.style, ...styleUpdates },
    });
  }

  function updateCustomStyle(
    rowIndex: number,
    elementId: string,
    key: string,
    value: string
  ) {
    const row = config.rows[rowIndex];
    const element = row.elements.find((e) => e._id === elementId);
    if (!element) return;

    const custom = { ...element.style?.custom || {}, [key]: value };
    updateStyle(rowIndex, elementId, { custom });
  }

  function removeCustomStyle(rowIndex: number, elementId: string, key: string) {
    const row = config.rows[rowIndex];
    const element = row.elements.find((e) => e._id === elementId);
    if (!element) return;

    const custom = { ...element.style?.custom || {} };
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
    const {
      rowIndex: sourceRowIndex,
      elementIndex: sourceElementIndex,
      element,
    } = draggedElement;
    config.rows[sourceRowIndex].elements = config.rows[
      sourceRowIndex
    ].elements.filter((_, i) => i !== sourceElementIndex);
    const newRow = createInternalRow([element]);
    config.rows = [newRow, ...config.rows];
    const adjustedSourceIndex = sourceRowIndex + 1;
    if (
      config.rows[adjustedSourceIndex].elements.length === 0 &&
      config.rows.length > 1
    ) {
      config.rows = config.rows.filter((_, i) => i !== adjustedSourceIndex);
    }
    draggedElement = null;
    dragOverRowIndex = null;
  }

  function handleDropNewRowBottom(e: DragEvent) {
    e.preventDefault();
    if (!draggedElement) return;
    const {
      rowIndex: sourceRowIndex,
      elementIndex: sourceElementIndex,
      element,
    } = draggedElement;
    config.rows[sourceRowIndex].elements = config.rows[
      sourceRowIndex
    ].elements.filter((_, i) => i !== sourceElementIndex);
    const newRow = createInternalRow([element]);
    config.rows = [...config.rows, newRow];
    if (
      config.rows[sourceRowIndex].elements.length === 0 &&
      config.rows.length > 1
    ) {
      config.rows = config.rows.filter((_, i) => i !== sourceRowIndex);
    }
    draggedElement = null;
    dragOverRowIndex = null;
  }

  function handleDrop(e: DragEvent, targetRowIndex: number) {
    e.preventDefault();
    if (!draggedElement) return;
    const {
      rowIndex: sourceRowIndex,
      elementIndex: sourceElementIndex,
      element,
    } = draggedElement;
    config.rows[sourceRowIndex].elements = config.rows[
      sourceRowIndex
    ].elements.filter((_, i) => i !== sourceElementIndex);
    config.rows[targetRowIndex].elements = [
      ...config.rows[targetRowIndex].elements,
      element,
    ];
    if (
      config.rows[sourceRowIndex].elements.length === 0 &&
      config.rows.length > 1
    ) {
      config.rows = config.rows.filter((_, i) => i !== sourceRowIndex);
    }
    draggedElement = null;
    dragOverRowIndex = null;
  }

  function handleDragEnd() {
    draggedElement = null;
    dragOverRowIndex = null;
  }

  async function resetToDefault() {
    try {
      config = initializeInternalConfig(await fresh(getStarterClockFace()));
    } catch (err) {
      toast.error(remoteErrorMessage(err, "Failed to reset clock face"));
      return;
    }
    clockName = "My clock face";
    selectedElementId = null;
    history.clear();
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
      clockName = clockFace.name ?? "My clock face";
      if (clockFace.config) {
        config = initializeInternalConfig(clockFace.config);
      }
      history.clear();
    } catch (err) {
      console.error("Failed to load clock face:", err);
      toast.error(remoteErrorMessage(err, "Failed to load clock face"));
      goto(resolve('clock'));
    } finally {
      loading = false;
    }
  }

  function openClock() {
    if (!clockFaceId) return;
    goto(resolve("/(unauthenticated)/clock/[id]", { id: clockFaceId }));
  }

  async function copyLink() {
    if (await copy.copy(`${window.location.origin}/clock/${clockFaceId}`)) {
      toast.success(
        "Link copied. Anyone with this link can see live glucose readings, with no sign-in."
      );
    }
  }

  async function saveConfiguration() {
    if (!browser || !clockFaceId) return;
    await save.run(async () => {
      await updateClockFace({
        id: clockFaceId,
        request: { name: clockName, config: toApiConfig(config) },
      });
      toast.success("Clock face saved");
    });
  }
</script>

<svelte:window onkeydown={handleKeydown}></svelte:window>
<svelte:head><title>Clock builder - Nocturne</title></svelte:head>

{#snippet chartElementPreview(element: InternalElement)}
  <GlucoseChartCard
    heightClass="h-full"
    defaultFocusHours={element.hours || 3}
    showPredictions={element.chartConfig?.showPredictions ?? false}
    glucoseUnits={faceUnits(config.settings)}
  />
{/snippet}

{#snippet removeButton(rowIndex: number, elementId: string)}
  <Button
    variant="destructive"
    size="icon-2xs"
    class="absolute -right-2 -top-2 z-10"
    onclick={(e) => {
      e.stopPropagation();
      removeElement(rowIndex, elementId);
    }}
    aria-label="Remove element"
  >
    <X />
  </Button>
{/snippet}

{#snippet draggableElement(
  element: InternalElement,
  rowIndex: number,
  elementIndex: number
)}
  {@const hiddenNow = isTrackerHiddenNow(element, previewData)}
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
          ? 'border-2 border-dashed border-primary/60'
          : 'ring-2 ring-primary ring-offset-2 ring-offset-black'
        : hiddenNow
          ? 'border border-dashed border-transparent hover:border-white/40'
          : 'hover:ring-1 hover:ring-white/30'}"
      onclick={() => selectedElementId = element._id}
    >
      {#if element.type === "chart"}
        <div
          class="overflow-hidden rounded"
          style="width: {element.width || 400}px; height: {element.height ||
            200}px;"
        >
          {@render chartElementPreview(element)}
        </div>
      {:else}
        <ClockElementPreview
          element={element}
          settings={config.settings}
          glucose={glucose}
          now={currentTime}
          data={previewData}
        />
      {/if}
    </button>
    {#if selectedElementId === element._id}
      {@render removeButton(rowIndex, element._id)}
    {/if}
  </div>
{/snippet}

{#snippet elementRow(row: InternalRow, rowIndex: number)}
  <div
    class="group flex min-h-[40px] items-center gap-2 rounded-lg px-2 py-1 transition-colors {dragOverRowIndex ===
    rowIndex
      ? 'bg-primary/20 ring-2 ring-primary'
      : 'hover:bg-white/5'}"
    ondragover={(e) => handleDragOver(e, rowIndex)}
    ondragleave={handleDragLeave}
    ondrop={(e) => handleDrop(e, rowIndex)}
    role="list"
  >
    {#each row.elements as element, elementIndex (element._id)}
      {#if !(element.type === "chart" && element.chartConfig?.asBackground)}
        {@render draggableElement(element, rowIndex, elementIndex)}
      {/if}
    {/each}

    {#if row.elements.filter((e) => !(e.type === "chart" && e.chartConfig?.asBackground)).length === 0}
      <span class="text-sm text-white/30">Drop elements here</span>
    {/if}
  </div>
{/snippet}

{#if loading}
  <div class="flex min-h-dvh items-center justify-center bg-background">
    <Loader2 class="size-12 animate-spin text-muted-foreground" />
  </div>
{:else}
  <div class="@container flex min-h-dvh flex-col bg-background text-foreground">
    <!-- Header -->
    <ClockBuilderHeader
      clockName={clockName}
      {screen}
      saving={save.busy}
      saved={save.saved}
      canUndo={history.canUndo}
      canRedo={history.canRedo}
      onNameChange={(name) => clockName = name}
      onUndo={() => history.undo()}
      onRedo={() => history.redo()}
      onCopyLink={copyLink}
      onSave={saveConfiguration}
      onPreview={openClock}
    >
      <DisplaySettings
        settings={config.settings}
        hasBackgroundImage={hasBackgroundImage}
        open={settingsOpen}
        onOpenChange={(open) => settingsOpen = open}
        onSettingsChange={(settings) => config.settings = settings}
        onReset={resetToDefault}
      />
    </ClockBuilderHeader>

    <!-- Main content -->
    <div class="flex min-w-0 flex-1 overflow-hidden @max-2xl:flex-col">
      <!-- Preview Canvas -->
      <div class="relative flex min-w-0 flex-1 flex-col overflow-hidden @max-2xl:min-h-96">
        <div
          class="absolute inset-4 flex flex-col items-center justify-center overflow-auto rounded-xl border-2 border-dashed border-muted-foreground/30"
          style={previewBgStyle}
        >
          <!-- Background overlay for image opacity -->
          {#if hasBackgroundImage}
            <div
              class="absolute inset-0 bg-black"
              style="opacity: {overlayOpacity}"
            ></div>
          {/if}

          <!-- Background chart -->
          {#if backgroundChart}
            {@const bgChartRowIndex = config.rows.findIndex((r) =>
              r.elements.some((e) => e._id === backgroundChart._id)
            )}
            <div class="absolute inset-0 z-0">
              {@render chartElementPreview(backgroundChart)}
            </div>
            <!-- Background chart selection button -->
            <div class="absolute left-2 top-2 z-20">
              <!-- eslint-disable-next-line no-restricted-syntax -- element selector on the clock canvas -->
              <button
                type="button"
                class="rounded bg-black/50 px-2 py-1 text-xs text-white/70 transition-all hover:bg-black/70 hover:text-white {selectedElementId === backgroundChart._id ? 'ring-2 ring-primary' : ''}"
                onclick={() => selectedElementId = backgroundChart._id}
              >Background chart</button>

              {#if selectedElementId === backgroundChart._id}
                {@render removeButton(bgChartRowIndex, backgroundChart._id)}
              {/if}
            </div>
          {/if}

          <!-- Rows -->
          <div class="relative z-10 flex flex-col items-center gap-3 p-6">
            <!-- Top drop zone for new row (when dragging) or add menu -->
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
                onOpenChange={(open) => addMenuOpen = open ? "top" : null}
                {parts}
                onAddElement={addElement}
              />
            {/if}

            {#each config.rows as row, rowIndex (row._id)}
              {@render elementRow(row, rowIndex)}
            {/each}

            <!-- Bottom drop zone for new row -->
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
                onOpenChange={(open) => addMenuOpen = open ? "bottom" : null}
                {parts}
                onAddElement={addElement}
              />
            {/if}
          </div>
        </div>
      </div>

      <!-- Element Inspector Sidebar -->
      {#if selectedElement}
        {@const { element, rowIndex } = selectedElement}
        <ElementInspector
          element={element}
          trackerDefinitions={trackerDefinitions}
          {parts}
          onClose={() => selectedElementId = null}
          onRemove={() => removeElement(rowIndex, element._id)}
          onUpdateElement={(updates) =>
            updateElement(rowIndex, element._id, updates)}
          onUpdateStyle={(styleUpdates) =>
            updateStyle(rowIndex, element._id, styleUpdates)}
          onUpdateCustomStyle={(key, value) =>
            updateCustomStyle(rowIndex, element._id, key, value)}
          onRemoveCustomStyle={(key) =>
            removeCustomStyle(rowIndex, element._id, key)}
        />
      {/if}
    </div>
  </div>
{/if}
