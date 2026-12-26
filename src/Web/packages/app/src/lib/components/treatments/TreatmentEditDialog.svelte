<script lang="ts">
  import { uniqueBy } from "#lib/utils/collections.js";
  import { DeviceEventType } from "#lib/api/index.js";
  import type {
    BolusType,
    GlucoseType,
    GlucoseUnit,
    PatientInsulin,
    TreatmentInsulinContext,
    InsulinFormulation,
    CreateBasalInjectionRequest,
  } from "#lib/api/index.js";
  import { InsulinCategory as InsulinCategoryEnum, InsulinRole } from "#lib/api/index.js";
  import { inferredDeviceEventText } from "./edit-dialog/inferred-device-event-text.svelte.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import { entryCategoryName } from "#lib/constants/entry-category-labels.svelte.js";
  import { getEntryStyle } from "#lib/constants/entry-categories.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import { IsMobile } from "#lib/hooks/is-mobile.svelte.js";
  import { untrack } from "svelte";
  import { useDialogHistory, type DialogHistoryParam } from "#lib/hooks/dialog-history.svelte.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Apple from "@lucide/svelte/icons/apple";
  import Droplet from "@lucide/svelte/icons/droplet";
  import FileText from "@lucide/svelte/icons/file-text";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import Clock from "@lucide/svelte/icons/clock";
  import Database from "@lucide/svelte/icons/database";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import WandSparkles from "@lucide/svelte/icons/wand-sparkles";
  import { fromAbsolute, getLocalTimeZone } from "@internationalized/date";
  import { formatDateTimeCompact } from "#lib/utils/formatting.js";
  import { timeOnDay } from "#lib/utils/date-range.js";
  import TimeZoneLine from "#lib/components/shared/TimeZoneLine.svelte";
  import * as patientRemote from "#lib/api/generated/patientRecords.generated.remote.js";
  import { getCatalog } from "#lib/api/generated/insulinCatalogs.generated.remote.js";
  import BolusFormFields from "./edit-dialog/BolusFormFields.svelte";
  import CarbsFormFields from "./edit-dialog/CarbsFormFields.svelte";
  import BGCheckFormFields from "./edit-dialog/BGCheckFormFields.svelte";
  import NoteFormFields from "./edit-dialog/NoteFormFields.svelte";
  import DeviceEventFormFields from "./edit-dialog/DeviceEventFormFields.svelte";
  import BasalInjectionFormFields from "./edit-dialog/BasalInjectionFormFields.svelte";
  import LinkedRecordsPanel from "./edit-dialog/LinkedRecordsPanel.svelte";
  import InsulinFormFields from "#lib/components/patient/InsulinFormFields.svelte";
  import { FormError, useSubmission } from "#lib/forms/index.js";
  import { missingAmountReason, holdReasons } from "#lib/components/entries/held-save.svelte.js";
  import { numberFields, type NumberFields } from "#lib/components/entries/number-fields.js";
  import { ownGlucoseUnit } from "#lib/components/entries/own-glucose-unit.js";
  import { basalInsulinsInUse } from "#lib/components/patient/insulins-in-use.js";
  import { missingBolusParts } from "#lib/components/entries/extended-bolus-parts.svelte.js";

  interface Props {
    open: boolean;
    record: EntryRecord | null;
    correlatedRecords?: EntryRecord[];
    isLoading?: boolean;
    onClose: () => void;
    onSave: (record: EntryRecord) => void;
    onDelete?: (record: EntryRecord) => void;
    /**
     * When set, the open dialog is reflected in this URL search param so it can be reloaded /
     * deep-linked (the owning page resolves the param on load). Omit for plain back-button
     * dismissal via an opaque history flag.
     */
    historyParam?: DialogHistoryParam;
    /**
     * The patient's zone, where the page around the dialog reads its times in it; else the
     * viewer's.
     */
    timeZone?: string;
  }

  let {
    open = $bindable(),
    record,
    correlatedRecords = [],
    isLoading = false,
    onClose,
    onSave,
    onDelete,
    historyParam,
    timeZone,
  }: Props = $props();

  // On mobile, present the editor as a bottom sheet instead of a centered dialog.
  const isMobile = new IsMobile();

  // Let the browser back button (and mobile back gesture) dismiss the dialog.
  // `historyParam` is stable config supplied at mount, so reading it once is
  // intentional (untrack avoids the reactive-capture warning).
  useDialogHistory(
    () => open,
    () => onClose(),
    { param: untrack(() => historyParam) }
  );

  // Override record for viewing linked records (null = use the `record` prop)
  let overrideRecord = $state<EntryRecord | null>(null);

  // When the record prop changes (new dialog open), clear the override
  $effect(() => {
    void record; // track the prop
    overrideRecord = null;
  });

  // The currently displayed record: override (linked record click) or the prop
  let activeRecord = $derived(overrideRecord ?? record);

  // Form states per kind
  interface BolusForm {
    insulin: number | null | undefined;
    bolusType: BolusType | undefined;
    programmed: number | undefined;
    delivered: number | undefined;
    duration: number | undefined;
    immediateInsulin: number | undefined;
    automatic: boolean;
    insulinType: string;
    patientInsulinId: string | undefined;
  }

  let bolusForm = $state<BolusForm>({
    insulin: undefined,
    bolusType: undefined,
    programmed: undefined,
    delivered: undefined,
    duration: undefined,
    immediateInsulin: undefined,
    automatic: false,
    insulinType: "",
    patientInsulinId: undefined,
  });

  interface CarbsForm {
    carbs: number | null | undefined;
    absorptionTime: number | undefined;
    carbTime: number | undefined;
  }

  let carbsForm = $state<CarbsForm>({
    carbs: undefined,
    absorptionTime: undefined,
    carbTime: undefined,
  });

  interface BGCheckForm {
    glucose: number | null | undefined;
    glucoseType: GlucoseType | undefined;
    units: GlucoseUnit | undefined;
  }

  let bgCheckForm = $state<BGCheckForm>({
    glucose: undefined,
    glucoseType: undefined,
    units: undefined,
  });

  let noteForm = $state({
    text: "",
    eventType: "",
    isAnnouncement: false,
  });

  let deviceEventForm = $state<{ eventType: DeviceEventType | undefined; notes: string }>({
    eventType: undefined,
    notes: "",
  });

  let basalInjectionForm = $state<Partial<CreateBasalInjectionRequest>>({
    patientInsulinId: undefined,
    units: undefined,
    notes: "",
  });

  // Load patient insulins for the dropdown
  const insulinsResource = patientRemote.getInsulins();
  let patientInsulins = $derived<PatientInsulin[]>(insulinsResource.current ?? []);

  // Load insulin catalog for "add new" form
  const catalogResource = getCatalog(undefined);
  let catalog = $derived<InsulinFormulation[]>(catalogResource.current ?? []);

  // Inline "add new insulin" state
  let showAddInsulin = $state(false);
  let addCategory = $state("");
  let addFormulationId = $state("");
  let addName = $state("");
  let addRole = $state("");
  let addDia = $state<number | null>(null);
  let addPeak = $state<number | null>(null);
  let addCurve = $state("");
  let addConcentration = $state<number | null>(null);
  let addIsOwnInsulin = $state(false);

  let addFormulations = $derived(
    addCategory ? catalog.filter((f) => f.category === addCategory) : []
  );

  function onAddCategoryChange() {
    addFormulationId = "";
    addName = "";
    const isLongActing =
      addCategory === InsulinCategoryEnum.LongActing ||
      addCategory === InsulinCategoryEnum.UltraLongActing;
    addRole = isLongActing ? InsulinRole.Basal : InsulinRole.Bolus;
    addDia = null;
    addPeak = null;
    addCurve = "";
    addConcentration = null;
  }

  function onAddFormulationChange() {
    const formulation = catalog.find((f) => f.id === addFormulationId);
    if (formulation) {
      addName = formulation.name ?? "";
      addDia = formulation.defaultDia ?? null;
      addPeak = formulation.defaultPeak ?? null;
      addCurve = formulation.curve ?? "";
      addConcentration = formulation.concentration ?? null;
    }
  }

  function resetAddForm() {
    showAddInsulin = false;
    addInsulinSubmission.clear();
    addCategory = "";
    addFormulationId = "";
    addName = "";
    addRole = "";
    addDia = null;
    addPeak = null;
    addCurve = "";
    addConcentration = null;
    addIsOwnInsulin = false;
  }

  const addInsulinForm = patientRemote.createInsulin;
  const addInsulinSubmission = useSubmission();

  let addSaving = $derived(!!addInsulinForm.pending);

  // Common timestamp field (mills)
  let editMills = $state<number>(Date.now());

  // Sync form state from activeRecord
  $effect(() => {
    if (!activeRecord) return;
    editMills = activeRecord.data.mills ?? Date.now();

    switch (activeRecord.kind) {
      case "bolus": {
        const d = activeRecord.data;
        bolusForm = {
          insulin: d.insulin,
          bolusType: d.bolusType ?? undefined,
          programmed: d.programmed ?? undefined,
          delivered: d.delivered ?? undefined,
          duration: d.duration ?? undefined,
          immediateInsulin: d.immediateInsulin ?? undefined,
          automatic: d.automatic ?? false,
          insulinType: d.insulinType ?? "",
          patientInsulinId: d.insulinContext?.patientInsulinId ?? undefined,
        };
        break;
      }
      case "carbs": {
        const d = activeRecord.data;
        carbsForm = {
          carbs: d.carbs,
          absorptionTime: d.absorptionTime ?? undefined,
          carbTime: d.carbTime ?? undefined,
        };
        break;
      }
      case "bgCheck": {
        const d = activeRecord.data;
        bgCheckForm = {
          glucose: d.glucose,
          glucoseType: d.glucoseType ?? undefined,
          units: d.units ?? (d.id ? undefined : untrack(ownGlucoseUnit)),
        };
        break;
      }
      case "note": {
        const d = activeRecord.data;
        noteForm = {
          text: d.text ?? "",
          eventType: d.eventType ?? "",
          isAnnouncement: d.isAnnouncement ?? false,
        };
        break;
      }
      case "deviceEvent": {
        const d = activeRecord.data;
        deviceEventForm = {
          eventType: d.eventType ?? undefined,
          notes: d.notes ?? "",
        };
        break;
      }
      case "basalInjection": {
        const d = activeRecord.data;
        basalInjectionForm = {
          patientInsulinId: d.insulinContext?.patientInsulinId ?? undefined,
          units: d.units ?? undefined,
          notes: d.notes ?? "",
        };
        break;
      }
    }
  });

  let basalEligibleInsulins = $derived(
    basalInsulinsInUse(patientInsulins, editMills, activeRecord?.data.utcOffset)
  );

  // Correlation group: all records sharing the same correlationId
  let correlationGroup = $derived.by(() => {
    if (!record) return [];
    return uniqueBy([record, ...correlatedRecords], (r) => r.data.id || null);
  });

  // Icon per kind
  const kindIcon = {
    bolus: Syringe,
    carbs: Apple,
    bgCheck: Droplet,
    note: FileText,
    deviceEvent: Smartphone,
    basalInjection: Syringe,
  };

  let activeStyle = $derived(activeRecord ? getEntryStyle(activeRecord.kind) : null);
  let ActiveKindIcon = $derived(activeRecord ? kindIcon[activeRecord.kind] : null);

  // A record without an id is being created rather than edited. Drives the
  // title/description/button copy and suppresses edit-only chrome.
  let isCreate = $derived(!activeRecord?.data.id);

  function insulinContextFor(
    patientInsulinId: string | undefined,
    existing: TreatmentInsulinContext | undefined
  ): TreatmentInsulinContext | undefined {
    const selected = patientInsulins.find((i) => i.id === patientInsulinId);
    if (!selected) return existing;
    return {
      patientInsulinId: selected.id,
      insulinName: selected.name,
      dia: selected.dia,
      peak: selected.peak,
      curve: selected.curve,
      concentration: selected.concentration,
    };
  }

  /** The shown record with the person's changes laid over it. */
  function editedRecord(record: EntryRecord): EntryRecord {
    const mills = editMills;
    switch (record.kind) {
      case "bolus": {
        const { patientInsulinId, insulin, ...bolusFields } = bolusForm;
        return {
          kind: "bolus",
          data: {
            ...record.data,
            mills,
            ...bolusFields,
            insulin: insulin ?? undefined,
            insulinContext: insulinContextFor(patientInsulinId, record.data.insulinContext),
          },
        };
      }
      case "carbs":
        return {
          kind: "carbs",
          data: { ...record.data, mills, ...carbsForm, carbs: carbsForm.carbs ?? undefined },
        };
      case "bgCheck":
        return {
          kind: "bgCheck",
          data: {
            ...record.data,
            mills,
            ...bgCheckForm,
            glucose: bgCheckForm.glucose ?? undefined,
          },
        };
      case "note":
        return { kind: "note", data: { ...record.data, mills, ...noteForm } };
      case "deviceEvent":
        return { kind: "deviceEvent", data: { ...record.data, mills, ...deviceEventForm } };
      case "basalInjection":
        return {
          kind: "basalInjection",
          data: {
            ...record.data,
            mills,
            units: basalInjectionForm.units ?? undefined,
            notes: basalInjectionForm.notes ?? "",
            insulinContext: insulinContextFor(
              basalInjectionForm.patientInsulinId,
              record.data.insulinContext
            ),
          },
        };
    }
  }

  let fieldState = $state<NumberFields>();

  /** What the shown record still needs before it can be saved. */
  function missingFrom(record: EntryRecord) {
    const amount = missingAmountReason(editedRecord(record), !isCreate);
    if (amount || record.kind !== "bolus") return amount;
    return missingBolusParts(bolusForm, isCreate ? undefined : record.data);
  }

  /** Why the save is held. Empty when it is not. */
  const heldReasons = $derived(
    activeRecord ? holdReasons(fieldState, missingFrom(activeRecord)) : []
  );

  function handleSubmit() {
    if (!activeRecord || heldReasons.length > 0) return;
    onSave(editedRecord(activeRecord));
  }

  function switchToRecord(r: EntryRecord) {
    overrideRecord = r;
  }

  function formatMills(mills: number | undefined): string {
    if (!mills) return "\u2014";
    return formatDateTimeCompact(mills, timeZone);
  }

  // The input's value names no zone, so it has to be read back in the one it was written in.
  const inputZone = $derived(timeZone ?? getLocalTimeZone());

  function millsToInputValue(mills: number): string {
    return fromAbsolute(mills, inputZone).toString().slice(0, 16);
  }

  function inputValueToMills(value: string): number | undefined {
    return timeOnDay(value, value.slice(11, 16), inputZone)?.getTime();
  }
</script>

{#if isMobile.current}
  <Sheet.Root bind:open onOpenChange={(o) => !o && onClose()}>
    <Sheet.Content side="bottom" class="max-h-[90vh] overflow-y-auto p-6">
      {@render dialogBody()}
    </Sheet.Content>
  </Sheet.Root>
{:else}
  <Dialog.Root bind:open onOpenChange={(o) => !o && onClose()}>
    <Dialog.Content
      data-testid="treatment-edit-dialog"
      class="max-w-lg max-h-[90vh] overflow-y-auto"
    >
      {@render dialogBody()}
    </Dialog.Content>
  </Dialog.Root>
{/if}

{#snippet dialogBody()}
  {#if activeRecord && activeStyle && ActiveKindIcon}
    <Dialog.Header>
      <Dialog.Title class="flex items-center gap-2">
        <Badge variant={activeStyle.badge}>
          <ActiveKindIcon class="mr-1 h-3.5 w-3.5" />
          {entryCategoryName(activeRecord.kind)}
        </Badge>
        {isCreate ? "Add record" : "Edit record"}
      </Dialog.Title>
      <Dialog.Description>
        {isCreate ? "Log a new record." : "Edit the details of this record."}
      </Dialog.Description>
    </Dialog.Header>

    <form
      onsubmit={(e) => {
        e.preventDefault();
        handleSubmit();
      }}
      novalidate
      class="space-y-4"
      {@attach numberFields((fields) => (fieldState = fields))}
    >
      <!-- Read-only metadata -->
      {#if !isCreate}
        <div class="flex flex-wrap gap-4 text-sm text-muted-foreground bg-muted/30 rounded-lg p-3">
          <div class="flex items-center gap-1.5">
            <Clock class="h-3.5 w-3.5" />
            <span>{formatMills(activeRecord.data.mills)}</span>
          </div>
          {#if activeRecord.data.device}
            <div class="flex items-center gap-1.5">
              <Smartphone class="h-3.5 w-3.5" />
              <span>{activeRecord.data.device}</span>
            </div>
          {/if}
          {#if activeRecord.data.dataSource}
            <div class="flex items-center gap-1.5">
              <Database class="h-3.5 w-3.5" />
              <span>{activeRecord.data.dataSource}</span>
            </div>
          {/if}
        </div>
      {/if}

      <!-- Date and Time -->
      <div class="space-y-2">
        <Label for="datetime">Date & time</Label>
        <Input
          id="datetime"
          type="datetime-local"
          value={millsToInputValue(editMills)}
          onchange={(e: Event & { currentTarget: HTMLInputElement }) => {
            editMills = inputValueToMills(e.currentTarget.value) ?? editMills;
          }}
        />
        {#if timeZone}
          <TimeZoneLine {timeZone} />
        {/if}
      </div>

      {#if activeRecord.kind === "bolus"}
        <BolusFormFields
          bind:form={bolusForm}
          {patientInsulins}
          storedInsulin={activeRecord.data.insulinContext}
          typeLocked={!isCreate}
          onAddInsulin={() => {
            addInsulinSubmission.clear();
            showAddInsulin = !showAddInsulin;
          }}
        />
      {:else if activeRecord.kind === "carbs"}
        <CarbsFormFields bind:form={carbsForm} />
      {:else if activeRecord.kind === "bgCheck"}
        <BGCheckFormFields bind:form={bgCheckForm} />
      {:else if activeRecord.kind === "note"}
        <NoteFormFields bind:form={noteForm} author={activeRecord.data.author} />
      {:else if activeRecord.kind === "deviceEvent"}
        {#if activeRecord.data.isInferred}
          <div
            data-testid="inferred-device-event"
            class="flex gap-2 rounded-lg border border-dashed p-3 text-sm text-muted-foreground"
          >
            <WandSparkles class="mt-0.5 h-4 w-4 shrink-0" />
            <div class="space-y-1">
              <Badge variant="outline">Inferred</Badge>
              <p>{inferredDeviceEventText(activeRecord.data.eventType)}</p>
            </div>
          </div>
        {/if}
        <DeviceEventFormFields bind:form={deviceEventForm} />
      {:else if activeRecord.kind === "basalInjection"}
        <BasalInjectionFormFields
          bind:value={basalInjectionForm}
          basalInsulins={insulinsResource.current && basalEligibleInsulins}
          linkedName={
            insulinContextFor(basalInjectionForm.patientInsulinId, activeRecord.data.insulinContext)
              ?.insulinName
          }
        />
      {/if}

      <!-- An alert is announced each time it appears, so it waits until the field is left. -->
      <FormError issues={fieldState?.typing ? undefined : heldReasons} />

      <!-- Linked Records Panel -->
      <LinkedRecordsPanel
        records={correlationGroup}
        activeRecordId={activeRecord?.data.id ?? ""}
        onSwitch={switchToRecord}
        {timeZone}
      />

      <Dialog.Footer class="gap-2">
        {#if onDelete && activeRecord}
          <Button
            type="button"
            variant="destructive"
            onclick={() => activeRecord && onDelete(activeRecord)}
            disabled={isLoading}
            class="mr-auto"
          >
            <Trash2 class="mr-2 h-4 w-4" />
            Delete
          </Button>
        {/if}
        <Button type="button" variant="outline" onclick={onClose} disabled={isLoading}>
          Cancel
        </Button>
        <Button
          type="submit"
          disabled={
            isLoading ||
            heldReasons.length > 0 ||
            (activeRecord?.kind === "deviceEvent" &&
              deviceEventForm.eventType === DeviceEventType.Unknown)
          }
        >
          {isLoading ? "Saving..." : isCreate ? "Create record" : "Save changes"}
        </Button>
      </Dialog.Footer>
    </form>

    {#if activeRecord?.kind === "bolus" && showAddInsulin}
      <form
        class="border rounded-lg p-4 space-y-4 bg-muted/30 mt-4"
        {...addInsulinForm.enhance(async ({ submit }) => {
          await addInsulinSubmission.run(submit, () => {
            if (addInsulinForm.result) {
              const created: PatientInsulin = addInsulinForm.result;
              // One used only as basal is given as a long-acting injection, not as a bolus.
              if (created?.id && created.role !== InsulinRole.Basal) {
                bolusForm.patientInsulinId = created.id;
                bolusForm.insulinType = created.name ?? "";
              }
              resetAddForm();
            }
          });
        })}
      >
        <div class="flex items-center justify-between">
          <h4 class="text-sm font-medium">Add new insulin</h4>
        </div>
        <FormError issues={addInsulinSubmission.error} />
        <div class="space-y-4">
          <InsulinFormFields
            fields={addInsulinForm.fields}
            bind:category={addCategory}
            bind:formulationId={addFormulationId}
            bind:name={addName}
            bind:role={addRole}
            bind:dia={addDia}
            bind:peak={addPeak}
            bind:concentration={addConcentration}
            bind:isOwnInsulin={addIsOwnInsulin}
            isNew
            formulations={addFormulations}
            {catalog}
            onCategoryChange={onAddCategoryChange}
            onFormulationChange={onAddFormulationChange}
          />

          <!-- Hidden fields for form submission -->
          <input {...addInsulinForm.fields.isCurrent.as("hidden", true)} />
          {#if addDia != null}
            <input {...addInsulinForm.fields.dia.as("hidden", addDia)} />
          {/if}
          {#if addPeak != null}
            <input {...addInsulinForm.fields.peak.as("hidden", addPeak)} />
          {/if}
          {#if addCurve}
            <input {...addInsulinForm.fields.curve.as("hidden", addCurve)} />
          {/if}
          {#if addConcentration != null}
            <input {...addInsulinForm.fields.concentration.as("hidden", addConcentration)} />
          {/if}
          {#if addFormulationId}
            <input {...addInsulinForm.fields.formulationId.as("hidden", addFormulationId)} />
          {/if}
        </div>

        <div class="flex gap-2 justify-end mt-4">
          <Button type="button" variant="ghost" size="sm" onclick={resetAddForm}>Cancel</Button>
          <Button type="submit" size="sm" disabled={!addCategory || !addName.trim() || addSaving}>
            {addSaving ? "Adding..." : "Add insulin"}
          </Button>
        </div>
      </form>
    {/if}
  {:else}
    <Dialog.Header>
      <Dialog.Title>No record selected</Dialog.Title>
      <Dialog.Description>
        Select a row in the table to view and edit its details.
      </Dialog.Description>
    </Dialog.Header>
  {/if}
{/snippet}
