<script lang="ts">
  import { isRecord } from "#lib/utils/type-guards.js";
  import { useSubmission, type Submission } from "#lib/forms/index.js";
  import type {
    Bolus,
    CarbIntake,
    BGCheck,
    Note,
    DeviceEvent,
    BasalInjection,
  } from "#lib/api/index.js";
  import { BolusType, GlucoseType, GlucoseUnit, DeviceEventType } from "#lib/api/index.js";
  import type { EntryRecord, EntryCategoryId } from "#lib/constants/entry-categories.js";
  import { entryCategoryName } from "#lib/constants/entry-category-labels.svelte.js";
  import { ENTRY_CATEGORIES } from "#lib/constants/entry-categories.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import { IsMobile } from "#lib/hooks/is-mobile.svelte.js";
  import { useDialogHistory } from "#lib/hooks/dialog-history.svelte.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import BolusSection from "./BolusSection.svelte";
  import CarbIntakeSection, { type PendingFood } from "./CarbIntakeSection.svelte";
  import BGCheckSection from "./BGCheckSection.svelte";
  import NoteSection from "./NoteSection.svelte";
  import DeviceEventSection from "./DeviceEventSection.svelte";
  import BasalInjectionSection from "./BasalInjectionSection.svelte";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Apple from "@lucide/svelte/icons/apple";
  import Droplet from "@lucide/svelte/icons/droplet";
  import FileText from "@lucide/svelte/icons/file-text";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import { getDataSourceDisplayName } from "#lib/utils/data-source-display.svelte.js";
  import { toast } from "svelte-sonner";
  import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { untrack } from "svelte";
  import { randomUUID } from "#lib/utils/index.js";
  import { canWriteEntryKind } from "./can-log-events";
  import { useToastSubmission } from "#lib/forms/index.js";
  import {
    create as createBolusRemote,
    update as updateBolusRemote,
    remove as deleteBolus,
  } from "#lib/api/generated/bolus.generated.remote.js";
  import {
    create as createCarbIntakeRemote,
    update as updateCarbIntakeRemote,
    remove as deleteCarbIntake,
  } from "#lib/api/generated/carbIntakes.generated.remote.js";
  import { addCarbIntakeFood } from "#lib/api/generated/nutritions.generated.remote.js";
  import {
    create as createBGCheckRemote,
    update as updateBGCheckRemote,
    remove as deleteBGCheck,
  } from "#lib/api/generated/bgChecks.generated.remote.js";
  import {
    create as createNoteRemote,
    update as updateNoteRemote,
    remove as deleteNote,
  } from "#lib/api/generated/notes.generated.remote.js";
  import {
    create as createDeviceEventRemote,
    update as updateDeviceEventRemote,
    remove as deleteDeviceEvent,
  } from "#lib/api/generated/deviceEvents.generated.remote.js";
  import {
    create as createBasalInjectionRemote,
    update as updateBasalInjectionRemote,
    remove as deleteBasalInjection,
  } from "#lib/api/generated/basalInjections.generated.remote.js";

  const realtimeStore = tryGetRealtimeStore();

  // Remote forms are module singletons and attach to one <form> each, so every instance of this
  // dialog (the dashboard can mount several) takes its own keyed copy.
  const formKey = $props.id();
  const createBolusForm = createBolusRemote.for(formKey);
  const updateBolusForm = updateBolusRemote.for(formKey);
  const createCarbIntakeForm = createCarbIntakeRemote.for(formKey);
  const updateCarbIntakeForm = updateCarbIntakeRemote.for(formKey);
  const createBGCheckForm = createBGCheckRemote.for(formKey);
  const updateBGCheckForm = updateBGCheckRemote.for(formKey);
  const createNoteForm = createNoteRemote.for(formKey);
  const updateNoteForm = updateNoteRemote.for(formKey);
  const createDeviceEventForm = createDeviceEventRemote.for(formKey);
  const updateDeviceEventForm = updateDeviceEventRemote.for(formKey);
  const createBasalInjectionForm = createBasalInjectionRemote.for(formKey);
  const updateBasalInjectionForm = updateBasalInjectionRemote.for(formKey);

  interface Sections {
    bolus: Partial<Bolus> | null;
    carbs: Partial<CarbIntake> | null;
    bgCheck: Partial<BGCheck> | null;
    note: Partial<Note> | null;
    deviceEvent: Partial<DeviceEvent> | null;
    basalInjection: Partial<BasalInjection> | null;
  }

  interface Props {
    open: boolean;
    entry?: EntryRecord | null;
    correlatedRecords?: EntryRecord[];
    /** The time a new entry starts at; now when absent. Ignored when editing. */
    initialMills?: number;
    onClose: () => void;
  }

  let {
    open = $bindable(),
    entry = null,
    correlatedRecords = [],
    initialMills,
    onClose,
  }: Props = $props();

  // On mobile, present the editor as a bottom sheet instead of a centered dialog.
  const isMobile = new IsMobile();

  // Let the browser back button (and mobile back gesture) dismiss the dialog.
  useDialogHistory(
    () => open,
    () => onClose()
  );

  let sections = $state<Sections>({
    bolus: null,
    carbs: null,
    bgCheck: null,
    note: null,
    deviceEvent: null,
    basalInjection: null,
  });

  const freshIds = (): Record<EntryCategoryId, string> => ({
    bolus: randomUUID(),
    carbs: randomUUID(),
    bgCheck: randomUUID(),
    note: randomUUID(),
    deviceEvent: randomUUID(),
    basalInjection: randomUUID(),
  });

  /**
   * The id each section gives the record it creates. It stays the same until the dialog opens
   * again: a save whose answer was lost can have stored the record, and the next save must write
   * that one, not a second one.
   */
  let newRecordIds = $state(freshIds());
  /** The sections a save was tried for, whose next create is a repeat. */
  let attempted = $state<EntryCategoryId[]>([]);
  const entryId = $derived(entry?.data.id);
  $effect.pre(() => {
    void [open, entryId];
    newRecordIds = freshIds();
    attempted = [];
  });
  // Marked when a save ends and not when it starts: its forms are read in between.
  $effect(() => {
    if (!isSaving) return;
    const saving = untrack(() => activeSectionKeys);
    return () => {
      attempted = [...untrack(() => attempted), ...saving];
    };
  });

  let mills = $state<number>(Date.now());
  let openedMills = $state<number | null>(null);

  // The dialog has one time for records that can each have their own, so a stored record moves by what the
  // person changed.
  function timestampOf(kind: EntryCategoryId): string {
    const stored = [entry, ...correlatedRecords].find((r) => r?.kind === kind)?.data.mills;
    const moved = openedMills === null ? 0 : mills - openedMills;
    return new Date(stored === undefined ? mills : stored + moved).toISOString();
  }

  const deletion = useToastSubmission("Failed to delete entry");
  let carbsPendingFoods = $state<PendingFood[]>([]);

  // Form element refs for programmatic submission
  let bolusFormRef = $state<HTMLFormElement | null>(null);
  let carbsFormRef = $state<HTMLFormElement | null>(null);
  let bgCheckFormRef = $state<HTMLFormElement | null>(null);
  let noteFormRef = $state<HTMLFormElement | null>(null);
  let deviceEventFormRef = $state<HTMLFormElement | null>(null);
  let basalInjectionFormRef = $state<HTMLFormElement | null>(null);

  // Track form completion per section
  let bolusFormDone = $state(false);
  let carbsFormDone = $state(false);
  let bgCheckFormDone = $state(false);
  let noteFormDone = $state(false);
  let deviceEventFormDone = $state(false);
  let basalInjectionFormDone = $state(false);
  let saveError = $state<string | null>(null);
  let isSaving = $state(false);

  let isEditing = $derived(entry != null);
  let sourceDisplayName = $derived(
    entry ? getDataSourceDisplayName(entry.data.dataSource ?? entry.data.device) : null
  );

  function isEntryCategoryId(key: string): key is EntryCategoryId {
    return Object.hasOwn(ENTRY_CATEGORIES, key);
  }

  let activeSectionCount = $derived(Object.values(sections).filter((s) => s != null).length);

  const deviceEventLocked = $derived(sections.deviceEvent?.eventType === DeviceEventType.Unknown);
  const nothingToSave = $derived(deviceEventLocked && activeSectionCount === 1);

  let activeSectionKeys = $derived(
    Object.keys(sections)
      .filter(isEntryCategoryId)
      .filter((k) => sections[k] != null)
  );

  let inactiveSectionKeys = $derived(
    Object.keys(ENTRY_CATEGORIES)
      .filter(isEntryCategoryId)
      .filter((k) => sections[k] == null)
      .filter(canWriteEntryKind)
  );

  // Determine which form to use per section (create vs update)
  const existingBolusRecord = $derived(findExistingRecord("bolus"));
  const activeBolusForm = $derived(
    existingBolusRecord?.data.id ? updateBolusForm : createBolusForm
  );
  // An update form takes the record's fields under `request`; a create form takes them flat.
  const bolusPayload = $derived(
    existingBolusRecord?.data.id ? updateBolusForm.fields.request : createBolusForm.fields
  );

  const existingCarbsRecord = $derived(findExistingRecord("carbs"));
  const activeCarbsForm = $derived(
    existingCarbsRecord?.data.id ? updateCarbIntakeForm : createCarbIntakeForm
  );
  const carbsPayload = $derived(
    existingCarbsRecord?.data.id ? updateCarbIntakeForm.fields.request : createCarbIntakeForm.fields
  );

  const existingBGCheckRecord = $derived(findExistingRecord("bgCheck"));
  const activeBGCheckForm = $derived(
    existingBGCheckRecord?.data.id ? updateBGCheckForm : createBGCheckForm
  );
  const bgCheckPayload = $derived(
    existingBGCheckRecord?.data.id ? updateBGCheckForm.fields.request : createBGCheckForm.fields
  );

  const existingNoteRecord = $derived(findExistingRecord("note"));
  const activeNoteForm = $derived(existingNoteRecord?.data.id ? updateNoteForm : createNoteForm);
  const notePayload = $derived(
    existingNoteRecord?.data.id ? updateNoteForm.fields.request : createNoteForm.fields
  );

  const existingDeviceEventRecord = $derived(findExistingRecord("deviceEvent"));
  const activeDeviceEventForm = $derived(
    existingDeviceEventRecord?.data.id ? updateDeviceEventForm : createDeviceEventForm
  );
  const deviceEventPayload = $derived(
    existingDeviceEventRecord?.data.id
      ? updateDeviceEventForm.fields.request
      : createDeviceEventForm.fields
  );

  const existingBasalInjectionRecord = $derived(findExistingRecord("basalInjection"));
  const activeBasalInjectionForm = $derived(
    existingBasalInjectionRecord?.data.id ? updateBasalInjectionForm : createBasalInjectionForm
  );
  const basalInjectionPayload = $derived(
    existingBasalInjectionRecord?.data.id
      ? updateBasalInjectionForm.fields.request
      : createBasalInjectionForm.fields
  );

  // Aggregate pending state across all forms
  const formsPending = $derived(
    !!createBolusForm.pending ||
      !!updateBolusForm.pending ||
      !!createCarbIntakeForm.pending ||
      !!updateCarbIntakeForm.pending ||
      !!createBGCheckForm.pending ||
      !!updateBGCheckForm.pending ||
      !!createNoteForm.pending ||
      !!updateNoteForm.pending ||
      !!createDeviceEventForm.pending ||
      !!updateDeviceEventForm.pending ||
      !!createBasalInjectionForm.pending ||
      !!updateBasalInjectionForm.pending
  );

  const sectionIcons: Record<EntryCategoryId, typeof Syringe> = {
    bolus: Syringe,
    carbs: Apple,
    bgCheck: Droplet,
    note: FileText,
    deviceEvent: Smartphone,
    basalInjection: Syringe,
  };

  // Populate sections from entry and correlated records when dialog opens
  $effect(() => {
    if (!open) return;

    if (entry) {
      // Reset all sections
      const fresh: Sections = {
        bolus: null,
        carbs: null,
        bgCheck: null,
        note: null,
        deviceEvent: null,
        basalInjection: null,
      };

      // Populate primary entry
      populateSection(fresh, entry);

      // Populate correlated records
      for (const record of correlatedRecords) {
        populateSection(fresh, record);
      }

      sections = fresh;
      const opened = entry.data.mills ?? Date.now();
      mills = opened;
      openedMills = opened;
      carbsPendingFoods = [];
    } else {
      // New entry: default to Meal Bolus layout (bolus + carbs)
      sections = {
        bolus: {},
        carbs: {},
        bgCheck: null,
        note: null,
        deviceEvent: null,
        basalInjection: null,
      };
      mills = initialMills ?? Date.now();
      openedMills = null;
      carbsPendingFoods = [];
    }
  });

  function populateSection(target: Sections, record: EntryRecord) {
    switch (record.kind) {
      case "bolus":
        target.bolus = { ...record.data };
        break;
      case "carbs":
        target.carbs = { ...record.data };
        break;
      case "bgCheck":
        target.bgCheck = { ...record.data };
        break;
      case "note":
        target.note = { ...record.data };
        break;
      case "deviceEvent":
        target.deviceEvent = { ...record.data };
        break;
      case "basalInjection":
        target.basalInjection = { ...record.data };
        break;
    }
  }

  function addSection(key: EntryCategoryId) {
    sections[key] = {};
  }

  function removeSection(key: EntryCategoryId) {
    if (activeSectionCount <= 1) return;
    sections[key] = null;
  }

  function millsToInputValue(ms: number): string {
    const date = new Date(ms);
    const year = date.getFullYear();
    const month = (date.getMonth() + 1).toString().padStart(2, "0");
    const day = date.getDate().toString().padStart(2, "0");
    const hours = date.getHours().toString().padStart(2, "0");
    const minutes = date.getMinutes().toString().padStart(2, "0");
    return `${year}-${month}-${day}T${hours}:${minutes}`;
  }

  function inputValueToMills(value: string): number {
    return new Date(value).getTime();
  }

  /** Find the existing record that matches a section, if editing */
  function findExistingRecord(kind: EntryCategoryId): EntryRecord | undefined {
    if (entry?.kind === kind) return entry;
    return correlatedRecords.find((r) => r.kind === kind);
  }

  function handleSave() {
    isSaving = true;
    saveError = null;

    // Mark inactive sections as done immediately
    bolusFormDone = sections.bolus == null;
    carbsFormDone = sections.carbs == null;
    bgCheckFormDone = sections.bgCheck == null;
    noteFormDone = sections.note == null;
    deviceEventFormDone = sections.deviceEvent == null || deviceEventLocked;
    basalInjectionFormDone = sections.basalInjection == null;

    // Submit all active forms
    if (sections.bolus != null && bolusFormRef) {
      bolusFormRef.requestSubmit();
    }
    if (sections.carbs != null && carbsFormRef) {
      carbsFormRef.requestSubmit();
    }
    if (sections.bgCheck != null && bgCheckFormRef) {
      bgCheckFormRef.requestSubmit();
    }
    if (sections.note != null && noteFormRef) {
      noteFormRef.requestSubmit();
    }
    if (sections.deviceEvent != null && !deviceEventLocked && deviceEventFormRef) {
      deviceEventFormRef.requestSubmit();
    }
    if (sections.basalInjection != null && basalInjectionFormRef) {
      basalInjectionFormRef.requestSubmit();
    }
  }

  const bolusSubmission = useSubmission();
  const carbsSubmission = useSubmission();
  const bgCheckSubmission = useSubmission();
  const noteSubmission = useSubmission();
  const deviceEventSubmission = useSubmission();
  const basalInjectionSubmission = useSubmission();

  async function saveSection(
    section: Submission,
    submit: () => Promise<boolean>,
    result: () => unknown,
    failure: string,
    finish: () => void,
    onSaved?: (saved: unknown) => void | Promise<void>
  ) {
    try {
      let saved: unknown;
      await section.run(submit, async () => {
        saved = result();
        if (!saved) return false;
        realtimeStore?.noteTreatmentWrite();
        await onSaved?.(saved);
      });
      if (section.error || !saved) saveError ??= section.error ?? failure;
    } finally {
      finish();
    }
  }

  function checkAllDone() {
    if (
      bolusFormDone &&
      carbsFormDone &&
      bgCheckFormDone &&
      noteFormDone &&
      deviceEventFormDone &&
      basalInjectionFormDone
    ) {
      if (!saveError) {
        toast.success(isEditing ? "Entry updated" : "Entry created");
        open = false;
        onClose();
      } else {
        toast.error(saveError);
      }
      isSaving = false;
    }
  }

  // Watch for form completion
  $effect(() => {
    if (
      isSaving &&
      bolusFormDone &&
      carbsFormDone &&
      bgCheckFormDone &&
      noteFormDone &&
      deviceEventFormDone &&
      basalInjectionFormDone
    ) {
      checkAllDone();
    }
  });

  async function handleDelete() {
    const target = entry;
    const targetId = target?.data.id;
    if (!targetId) return;

    await deletion.run(async () => {
      const promises: Promise<unknown>[] = [];

      // Delete primary entry
      switch (target.kind) {
        case "bolus":
          promises.push(deleteBolus(targetId));
          break;
        case "carbs":
          promises.push(deleteCarbIntake(targetId));
          break;
        case "bgCheck":
          promises.push(deleteBGCheck(targetId));
          break;
        case "note":
          promises.push(deleteNote(targetId));
          break;
        case "deviceEvent":
          promises.push(deleteDeviceEvent(targetId));
          break;
        case "basalInjection":
          promises.push(deleteBasalInjection(targetId));
          break;
      }

      // Delete correlated records
      for (const record of correlatedRecords) {
        if (!record.data.id) continue;
        switch (record.kind) {
          case "bolus":
            promises.push(deleteBolus(record.data.id));
            break;
          case "carbs":
            promises.push(deleteCarbIntake(record.data.id));
            break;
          case "bgCheck":
            promises.push(deleteBGCheck(record.data.id));
            break;
          case "note":
            promises.push(deleteNote(record.data.id));
            break;
          case "deviceEvent":
            promises.push(deleteDeviceEvent(record.data.id));
            break;
          case "basalInjection":
            promises.push(deleteBasalInjection(record.data.id));
            break;
        }
      }

      const settled = await Promise.allSettled(promises);
      if (settled.some((r) => r.status === "fulfilled")) realtimeStore?.noteTreatmentWrite();
      const failed = settled.find((r) => r.status === "rejected");
      if (failed) throw failed.reason;
      toast.success("Entry deleted");
      open = false;
      onClose();
    });
  }
</script>

<!-- Hidden bolus form -->
{#if sections.bolus != null}
  {@const correlationId = activeSectionCount > 1 ? crypto.randomUUID() : undefined}
  <form
    bind:this={bolusFormRef}
    class="hidden"
    {...activeBolusForm.enhance(({ submit }) =>
      saveSection(
        bolusSubmission,
        submit,
        () => activeBolusForm.result,
        "Failed to save bolus",
        () => (bolusFormDone = true)
      )
    )}
  >
    {#if existingBolusRecord?.data.id}
      <input {...updateBolusForm.fields.id.as("hidden", existingBolusRecord.data.id)} />
    {/if}
    <input {...bolusPayload.timestamp.as("hidden", timestampOf("bolus"))} />
    {#if correlationId}
      <input {...bolusPayload.correlationId.as("hidden", correlationId)} />
    {/if}
    <input {...bolusPayload.insulin.as("hidden", sections.bolus?.insulin ?? 0)} />
    {#if !existingBolusRecord?.data.id}
      <input
        {...createBolusForm.fields.bolusType.as(
          "hidden",
          sections.bolus?.bolusType ?? BolusType.Normal
        )}
      />
    {/if}
    {#if sections.bolus?.duration != null}
      <input {...bolusPayload.duration.as("hidden", sections.bolus.duration)} />
    {/if}
    {#if sections.bolus?.programmed != null}
      <input {...bolusPayload.programmed.as("hidden", sections.bolus.programmed)} />
    {/if}
    {#if sections.bolus?.delivered != null}
      <input {...bolusPayload.delivered.as("hidden", sections.bolus.delivered)} />
    {/if}
    {#if sections.bolus?.insulinType}
      <input {...bolusPayload.insulinType.as("hidden", sections.bolus.insulinType)} />
    {/if}
    {#if sections.bolus?.unabsorbed != null}
      <input {...bolusPayload.unabsorbed.as("hidden", sections.bolus.unabsorbed)} />
    {/if}
    {#if activeBolusForm === createBolusForm}
      <input {...createBolusForm.fields.recordId.as("hidden", newRecordIds.bolus)} />
      <input {...createBolusForm.fields.isRepeat.as("hidden", attempted.includes("bolus"))} />
    {/if}
  </form>
{/if}

<!-- Hidden carbs form -->
{#if sections.carbs != null}
  {@const correlationId = activeSectionCount > 1 ? crypto.randomUUID() : undefined}
  <form
    bind:this={carbsFormRef}
    class="hidden"
    {...activeCarbsForm.enhance(({ submit }) =>
      saveSection(
        carbsSubmission,
        submit,
        () => activeCarbsForm.result,
        "Failed to save carb intake",
        () => (carbsFormDone = true),
        async (saved) => {
          // If creating with pending foods, add them
          if (!existingCarbsRecord?.data.id && carbsPendingFoods.length > 0) {
            const newId = isRecord(saved) ? saved.id : undefined;
            if (typeof newId === "string" && newId) {
              for (const pf of carbsPendingFoods) {
                await addCarbIntakeFood({ id: newId, request: pf.request });
              }
            }
          }
        }
      )
    )}
  >
    {#if existingCarbsRecord?.data.id}
      <input {...updateCarbIntakeForm.fields.id.as("hidden", existingCarbsRecord.data.id)} />
    {/if}
    <input {...carbsPayload.timestamp.as("hidden", timestampOf("carbs"))} />
    {#if correlationId}
      <input {...carbsPayload.correlationId.as("hidden", correlationId)} />
    {/if}
    <input {...carbsPayload.carbs.as("hidden", sections.carbs?.carbs ?? 0)} />
    {#if sections.carbs?.carbTime != null}
      <input {...carbsPayload.carbTime.as("hidden", sections.carbs.carbTime)} />
    {/if}
    {#if sections.carbs?.absorptionTime != null}
      <input {...carbsPayload.absorptionTime.as("hidden", sections.carbs.absorptionTime)} />
    {/if}
    {#if activeCarbsForm === createCarbIntakeForm}
      <input {...createCarbIntakeForm.fields.recordId.as("hidden", newRecordIds.carbs)} />
      <input {...createCarbIntakeForm.fields.isRepeat.as("hidden", attempted.includes("carbs"))} />
    {/if}
  </form>
{/if}

<!-- Hidden BG check form -->
{#if sections.bgCheck != null}
  <form
    bind:this={bgCheckFormRef}
    class="hidden"
    {...activeBGCheckForm.enhance(({ submit }) =>
      saveSection(
        bgCheckSubmission,
        submit,
        () => activeBGCheckForm.result,
        "Failed to save BG check",
        () => (bgCheckFormDone = true)
      )
    )}
  >
    {#if existingBGCheckRecord?.data.id}
      <input {...updateBGCheckForm.fields.id.as("hidden", existingBGCheckRecord.data.id)} />
    {/if}
    <input {...bgCheckPayload.timestamp.as("hidden", timestampOf("bgCheck"))} />
    <input {...bgCheckPayload.glucose.as("hidden", sections.bgCheck?.glucose ?? 0)} />
    <input
      {...bgCheckPayload.glucoseType.as(
        "hidden",
        sections.bgCheck?.glucoseType ?? GlucoseType.Finger
      )}
    />
    <input {...bgCheckPayload.units.as("hidden", sections.bgCheck?.units ?? GlucoseUnit.MgDl)} />
    {#if activeBGCheckForm === createBGCheckForm}
      <input {...createBGCheckForm.fields.recordId.as("hidden", newRecordIds.bgCheck)} />
      <input {...createBGCheckForm.fields.isRepeat.as("hidden", attempted.includes("bgCheck"))} />
    {/if}
  </form>
{/if}

<!-- Hidden note form -->
{#if sections.note != null}
  <form
    bind:this={noteFormRef}
    class="hidden"
    {...activeNoteForm.enhance(({ submit }) =>
      saveSection(
        noteSubmission,
        submit,
        () => activeNoteForm.result,
        "Failed to save note",
        () => (noteFormDone = true)
      )
    )}
  >
    {#if existingNoteRecord?.data.id}
      <input {...updateNoteForm.fields.id.as("hidden", existingNoteRecord.data.id)} />
    {/if}
    <input {...notePayload.timestamp.as("hidden", timestampOf("note"))} />
    <input {...notePayload.text.as("hidden", sections.note?.text ?? "")} />
    <input {...notePayload.isAnnouncement.as("hidden", sections.note?.isAnnouncement ?? false)} />
    {#if activeNoteForm === createNoteForm}
      <input {...createNoteForm.fields.recordId.as("hidden", newRecordIds.note)} />
      <input {...createNoteForm.fields.isRepeat.as("hidden", attempted.includes("note"))} />
    {/if}
  </form>
{/if}

<!-- Hidden device event form -->
{#if sections.deviceEvent != null}
  <form
    bind:this={deviceEventFormRef}
    class="hidden"
    {...activeDeviceEventForm.enhance(({ submit }) =>
      saveSection(
        deviceEventSubmission,
        submit,
        () => activeDeviceEventForm.result,
        "Failed to save device event",
        () => (deviceEventFormDone = true)
      )
    )}
  >
    {#if existingDeviceEventRecord?.data.id}
      <input {...updateDeviceEventForm.fields.id.as("hidden", existingDeviceEventRecord.data.id)} />
    {/if}
    <input {...deviceEventPayload.timestamp.as("hidden", timestampOf("deviceEvent"))} />
    <input
      {...deviceEventPayload.eventType.as(
        "hidden",
        sections.deviceEvent?.eventType ?? DeviceEventType.SiteChange
      )}
    />
    {#if sections.deviceEvent?.notes}
      <input {...deviceEventPayload.notes.as("hidden", sections.deviceEvent.notes)} />
    {/if}
    {#if activeDeviceEventForm === createDeviceEventForm}
      <input {...createDeviceEventForm.fields.recordId.as("hidden", newRecordIds.deviceEvent)} />
      <input
        {...createDeviceEventForm.fields.isRepeat.as("hidden", attempted.includes("deviceEvent"))}
      />
    {/if}
  </form>
{/if}

<!-- Hidden basal injection form -->
{#if sections.basalInjection != null}
  {@const correlationId = activeSectionCount > 1 ? crypto.randomUUID() : undefined}
  <form
    bind:this={basalInjectionFormRef}
    class="hidden"
    {...activeBasalInjectionForm.enhance(({ submit }) =>
      saveSection(
        basalInjectionSubmission,
        submit,
        () => activeBasalInjectionForm.result,
        "Failed to save basal injection",
        () => (basalInjectionFormDone = true)
      )
    )}
  >
    {#if existingBasalInjectionRecord?.data.id}
      <input
        {...updateBasalInjectionForm.fields.id.as("hidden", existingBasalInjectionRecord.data.id)}
      />
    {/if}
    <input {...basalInjectionPayload.timestamp.as("hidden", timestampOf("basalInjection"))} />
    {#if correlationId}
      <input {...basalInjectionPayload.correlationId.as("hidden", correlationId)} />
    {/if}
    {#if sections.basalInjection?.insulinContext?.patientInsulinId}
      <input
        {...basalInjectionPayload.patientInsulinId.as(
          "hidden",
          sections.basalInjection.insulinContext.patientInsulinId
        )}
      />
    {/if}
    <input {...basalInjectionPayload.units.as("hidden", sections.basalInjection?.units ?? 0)} />
    {#if sections.basalInjection?.notes}
      <input {...basalInjectionPayload.notes.as("hidden", sections.basalInjection.notes)} />
    {/if}
    {#if activeBasalInjectionForm === createBasalInjectionForm}
      <input
        {...createBasalInjectionForm.fields.recordId.as("hidden", newRecordIds.basalInjection)}
      />
      <input
        {...createBasalInjectionForm.fields.isRepeat.as(
          "hidden",
          attempted.includes("basalInjection")
        )}
      />
    {/if}
  </form>
{/if}

{#if isMobile.current}
  <Sheet.Root bind:open onOpenChange={(o) => !o && onClose()}>
    <Sheet.Content side="bottom" class="max-h-[90vh] overflow-y-auto p-6">
      {@render dialogBody()}
    </Sheet.Content>
  </Sheet.Root>
{:else}
  <Dialog.Root bind:open onOpenChange={(o) => !o && onClose()}>
    <Dialog.Content class="max-w-lg max-h-[85vh] overflow-y-auto">
      {@render dialogBody()}
    </Dialog.Content>
  </Dialog.Root>
{/if}

{#snippet dialogBody()}
  <Dialog.Header>
    <Dialog.Title>
      {isEditing ? "Edit entry" : "Log event"}
    </Dialog.Title>
    <Dialog.Description>
      {isEditing
        ? "Edit the details of this entry and its correlated records."
        : "Record insulin, carbs, or a different event. Add a section for each record."}
    </Dialog.Description>
  </Dialog.Header>

  <div class="space-y-4">
    <!-- Shared Timestamp -->
    <div class="space-y-1.5">
      <Label for="entry-timestamp">Date & time</Label>
      <Input
        id="entry-timestamp"
        type="datetime-local"
        value={millsToInputValue(mills)}
        onchange={(e: Event & { currentTarget: HTMLInputElement }) => {
          const val = e.currentTarget.value;
          if (val) mills = inputValueToMills(val);
        }}
      />
    </div>

    {#if isEditing && sourceDisplayName}
      <div class="flex items-center gap-2 text-sm">
        <span class="text-muted-foreground">Source:</span>
        <span class="font-medium">{sourceDisplayName}</span>
      </div>
    {/if}

    <Separator />

    <!-- Active Sections -->
    {#each activeSectionKeys as key, i (key)}
      {#if i > 0}
        <Separator />
      {/if}

      {#if key === "bolus" && sections.bolus != null}
        <BolusSection
          bind:bolus={sections.bolus}
          onRemove={activeSectionCount > 1 ? () => removeSection("bolus") : undefined}
        />
      {:else if key === "carbs" && sections.carbs != null}
        <CarbIntakeSection
          bind:carbIntake={sections.carbs}
          carbIntakeId={findExistingRecord("carbs")?.data.id}
          bind:pendingFoods={carbsPendingFoods}
          onRemove={activeSectionCount > 1 ? () => removeSection("carbs") : undefined}
        />
      {:else if key === "bgCheck" && sections.bgCheck != null}
        <BGCheckSection
          bind:bgCheck={sections.bgCheck}
          onRemove={activeSectionCount > 1 ? () => removeSection("bgCheck") : undefined}
        />
      {:else if key === "note" && sections.note != null}
        <NoteSection
          bind:note={sections.note}
          onRemove={activeSectionCount > 1 ? () => removeSection("note") : undefined}
        />
      {:else if key === "deviceEvent" && sections.deviceEvent != null}
        <DeviceEventSection
          bind:deviceEvent={sections.deviceEvent}
          onRemove={activeSectionCount > 1 ? () => removeSection("deviceEvent") : undefined}
        />
      {:else if key === "basalInjection" && sections.basalInjection != null}
        <BasalInjectionSection
          bind:injection={sections.basalInjection}
          onRemove={activeSectionCount > 1 ? () => removeSection("basalInjection") : undefined}
        />
      {/if}
    {/each}

    <!-- Add Section Dropdown -->
    {#if inactiveSectionKeys.length > 0}
      <DropdownMenu.Root>
        <DropdownMenu.Trigger>
          {#snippet child({ props }: { props: Record<string, unknown> })}
            <Button {...props} variant="outline" size="sm" class="w-full">
              <Plus class="mr-2 h-4 w-4" />
              Add section
            </Button>
          {/snippet}
        </DropdownMenu.Trigger>
        <DropdownMenu.Content align="start">
          {#each inactiveSectionKeys as key (key)}
            {@const Icon = sectionIcons[key]}
            <DropdownMenu.Item onclick={() => addSection(key)}>
              <Icon class="mr-2 h-4 w-4" />
              {entryCategoryName(key)}
            </DropdownMenu.Item>
          {/each}
        </DropdownMenu.Content>
      </DropdownMenu.Root>
    {/if}

    <!-- Footer -->
    <Dialog.Footer class="gap-2">
      {#if isEditing && entry?.data.id}
        <Button
          type="button"
          variant="destructive"
          onclick={handleDelete}
          disabled={isSaving || deletion.busy}
          class="mr-auto"
        >
          {#if deletion.busy}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Deleting...
          {:else}
            <Trash2 class="mr-2 h-4 w-4" />
            Delete
          {/if}
        </Button>
      {/if}
      <Button
        type="button"
        variant="outline"
        onclick={onClose}
        disabled={isSaving || deletion.busy}
      >
        Cancel
      </Button>
      <Button
        type="button"
        onclick={handleSave}
        disabled={isSaving || deletion.busy || formsPending || nothingToSave}
      >
        {#if isSaving || formsPending}
          <Loader2 class="mr-2 h-4 w-4 animate-spin" />
          Saving...
        {:else}
          {isEditing ? "Save changes" : "Save"}
        {/if}
      </Button>
    </Dialog.Footer>
  </div>
{/snippet}
