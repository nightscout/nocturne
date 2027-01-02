<script lang="ts">
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import TimeZoneLine from "#lib/components/shared/TimeZoneLine.svelte";
  import { clockInputMills, clockInputValue } from "#lib/utils/clock-input.js";
  import { tick } from "svelte";
  import { isRecord, nonEmptyString } from "#lib/utils/type-guards.js";
  import { FormError, useSubmission, type Submission } from "#lib/forms/index.js";
  import type {
    Bolus,
    CarbIntake,
    BGCheck,
    Note,
    DeviceEvent,
    BasalInjection,
  } from "#lib/api/index.js";
  import {
    BolusType,
    GlucoseType,
    GlucoseUnit,
    DeviceEventType,
    SitePlacementKind,
    type SiteRequest,
  } from "#lib/api/index.js";
  import { getSitePlacements } from "#lib/api/generated/sitePlacements.generated.remote.js";
  import { held } from "#lib/api/held-query.svelte.js";
  import SitePicker from "#lib/components/sites/SitePicker.svelte";
  import { EnabledSiteKinds } from "#lib/components/sites/enabled-kinds.svelte.js";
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
  import {
    getDataSourceDisplayName,
    uploadingAppName,
  } from "#lib/utils/data-source-display.svelte.js";
  import { toast } from "svelte-sonner";
  import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { untrack } from "svelte";
  import { randomUUID } from "#lib/utils/index.js";
  import { utcOffsetAt } from "#lib/utils/timezone.js";
  import { canWriteEntryKind } from "./can-log-events";
  import { keepsInsulin, noteSent, toUpdateRequest, unchangedFields } from "./entry-update-request";
  import { missingBolusParts } from "./extended-bolus-parts.svelte";
  import RequestFields from "./RequestFields.svelte";
  import { numberFields as readNumberFields, type NumberFields } from "./number-fields";
  import { isEntered, lacksAmount, missingAmountReason, holdReasons } from "./held-save.svelte";
  import { ownGlucoseUnit } from "./own-glucose-unit";
  import {
    amountOf,
    deleteEntries,
    lockedText,
    mayHaveWorked,
    offerUndo,
    refreshPage,
    removalText,
    type Deletion,
    type StoredEntry,
  } from "./entry-deletion.svelte";
  import {
    create as createBolusRemote,
    update as updateBolusRemote,
  } from "#lib/api/generated/bolus.generated.remote.js";
  import {
    create as createCarbIntakeRemote,
    update as updateCarbIntakeRemote,
  } from "#lib/api/generated/carbIntakes.generated.remote.js";
  import { addCarbIntakeFood } from "#lib/api/generated/nutritions.generated.remote.js";
  import {
    create as createBGCheckRemote,
    update as updateBGCheckRemote,
  } from "#lib/api/generated/bgChecks.generated.remote.js";
  import {
    create as createNoteRemote,
    update as updateNoteRemote,
  } from "#lib/api/generated/notes.generated.remote.js";
  import {
    create as createDeviceEventRemote,
    update as updateDeviceEventRemote,
  } from "#lib/api/generated/deviceEvents.generated.remote.js";
  import {
    create as createBasalInjectionRemote,
    update as updateBasalInjectionRemote,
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

  const zone = getRecordZone();

  // On mobile, present the editor as a bottom sheet instead of a centered dialog.
  const isMobile = new IsMobile();

  // Let the browser back button (and mobile back gesture) dismiss the dialog.
  useDialogHistory(
    () => open,
    () => setOpen(false)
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
  function millsOf(kind: EntryCategoryId): number {
    const stored = openedRecord(kind)?.data.mills;
    const moved = openedMills === null ? 0 : mills - openedMills;
    return stored === undefined ? mills : stored + moved;
  }
  const timestampOf = (kind: EntryCategoryId) => new Date(millsOf(kind)).toISOString();
  /** A record the dialog opened on keeps its offset, also when it has none. */
  function utcOffsetOf(kind: EntryCategoryId): number | undefined {
    const opened = openedRecord(kind);
    return opened ? opened.data.utcOffset : utcOffsetAt(millsOf(kind), zone.current);
  }

  let carbsPendingFoods = $state<PendingFood[]>([]);

  // Form element refs for programmatic submission
  let bolusFormRef = $state<HTMLFormElement | null>(null);
  let carbsFormRef = $state<HTMLFormElement | null>(null);
  let bgCheckFormRef = $state<HTMLFormElement | null>(null);
  let noteFormRef = $state<HTMLFormElement | null>(null);
  let deviceEventFormRef = $state<HTMLFormElement | null>(null);
  let basalInjectionFormRef = $state<HTMLFormElement | null>(null);

  let saveError = $state<string | null>(null);
  let isSaving = $state(false);
  let isDeleting = $state(false);
  const busy = () => isSaving || isDeleting;

  let isEditing = $derived(entry != null);
  let sourceDisplayName = $derived(
    entry ? getDataSourceDisplayName(entry.data.dataSource ?? entry.data.device) : null
  );

  function isEntryCategoryId(key: string): key is EntryCategoryId {
    return Object.hasOwn(ENTRY_CATEGORIES, key);
  }

  let activeSectionCount = $derived(Object.values(sections).filter((s) => s != null).length);

  const deviceEventLocked = $derived(sections.deviceEvent?.eventType === DeviceEventType.Unknown);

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

  type StoredRecord = Pick<EntryRecord["data"], "id" | "correlationId"> &
    Pick<Bolus, "duration" | "immediateInsulin" | "insulinType" | "insulinContext"> & {
      amount?: number;
    };

  /** The sections saved since the dialog opened, so that a second save updates them. */
  let savedRecords = $state<Partial<Record<EntryCategoryId, StoredRecord>>>({});

  /**
   * The records whose create lost its answer, as they were sent. Each may be stored, so a delete
   * includes it: one that finds nothing means that it never was.
   */
  let possibleRecords = $state<
    Partial<Record<EntryCategoryId, { stored: StoredEntry; sent: EntryRecord }>>
  >({});

  /** The ids of the records this dialog deleted since it opened. */
  let deletedIds = $state<string[]>([]);

  /** The kinds whose record the next save deletes. */
  let removals = $state<EntryCategoryId[]>([]);

  /** What Delete took and no Undo was offered for yet: a delete that failed in part can be repeated. */
  let taken: StoredEntry[] = [];

  /** The ids of the records whose last delete failed and may have worked. */
  let unsure: string[] = [];

  /** The records the dialog opened on that it did not delete. */
  const openedRecords = $derived(
    [entry, ...correlatedRecords].filter(
      (r): r is EntryRecord => r != null && !(r.data.id && deletedIds.includes(r.data.id))
    )
  );

  /** The first record of a kind that the dialog opened on, which is the one its section edits. */
  const openedRecord = (kind: EntryCategoryId) => openedRecords.find((r) => r.kind === kind);

  /** The stored record a section edits, or undefined when saving the section creates one. */
  function storedRecord(kind: EntryCategoryId): StoredRecord | undefined {
    return savedRecords[kind] ?? openedRecord(kind)?.data;
  }

  /**
   * Every record that is stored now, as last saved: those the dialog opened on and those it
   * created.
   */
  const storedEntries = $derived.by(() => {
    const saved = Object.keys(savedRecords)
      .filter(isEntryCategoryId)
      .flatMap((kind): StoredEntry[] => {
        const { id, amount } = savedRecords[kind] ?? {};
        return id ? [{ kind, id, amount }] : [];
      });
    const opened = openedRecords.flatMap((record): StoredEntry[] => {
      const { id } = record.data;
      if (!id || saved.some((s) => s.id === id)) return [];
      return [{ kind: record.kind, id, amount: amountOf(record) }];
    });
    return [...opened, ...saved];
  });

  const deletable = $derived([
    ...storedEntries.filter(({ kind }) => canWriteEntryKind(kind)),
    ...Object.values(possibleRecords).flatMap((possible) => possible?.stored ?? []),
  ]);
  const locked = $derived(storedEntries.filter(({ kind }) => !canWriteEntryKind(kind)));

  function removedEntry(kind: EntryCategoryId): StoredEntry | undefined {
    if (!removals.includes(kind)) return undefined;
    const id = openedRecord(kind)?.data.id;
    return storedEntries.find((stored) => stored.id === id) ?? possibleRecords[kind]?.stored;
  }

  /** The apps that uploaded a dose or carbs of this entry, which they count from their own copy. */
  const countingApps = $derived.by(() => {
    const doses = openedRecords.filter((r) => amountOf(r) !== undefined);
    const names = doses.map((r) => uploadingAppName(r.data));
    return [...new Set(names.filter((name) => name !== null))];
  });

  // Determine which form to use per section (create vs update)
  const existingBolus = $derived(storedRecord("bolus"));
  const activeBolusForm = $derived(existingBolus?.id ? updateBolusForm : createBolusForm);

  const existingCarbs = $derived(storedRecord("carbs"));
  const activeCarbsForm = $derived(existingCarbs?.id ? updateCarbIntakeForm : createCarbIntakeForm);

  const existingBGCheck = $derived(storedRecord("bgCheck"));
  const activeBGCheckForm = $derived(existingBGCheck?.id ? updateBGCheckForm : createBGCheckForm);

  const existingNote = $derived(storedRecord("note"));
  const activeNoteForm = $derived(existingNote?.id ? updateNoteForm : createNoteForm);

  const existingDeviceEvent = $derived(storedRecord("deviceEvent"));
  const activeDeviceEventForm = $derived(
    existingDeviceEvent?.id ? updateDeviceEventForm : createDeviceEventForm
  );

  const existingBasalInjection = $derived(storedRecord("basalInjection"));
  const activeBasalInjectionForm = $derived(
    existingBasalInjection?.id ? updateBasalInjectionForm : createBasalInjectionForm
  );

  const siteKinds = new EnabledSiteKinds();
  /** The place chosen in each section since the dialog opened. */
  let sites = $state<Partial<Record<EntryCategoryId, SiteRequest | null>>>({});
  // A stored injection has its site on the page of body sites, since its update takes none.
  const asksInjectionSite = $derived(
    canWriteEntryKind("deviceEvent") && siteKinds.has(SitePlacementKind.Injection)
  );
  const deviceEventSiteKind = $derived(
    canWriteEntryKind("deviceEvent")
      ? siteKinds.ofDeviceEvent(sections.deviceEvent?.eventType ?? DeviceEventType.SiteChange)
      : undefined
  );
  const storedSite = $derived(
    open && deviceEventSiteKind && existingDeviceEvent?.id
      ? held(getSitePlacements({ deviceEventId: existingDeviceEvent.id })).current?.data?.[0]
      : undefined
  );
  const deviceEventSite = $derived<SiteRequest | null>(
    sites.deviceEvent ??
      (storedSite ? { zone: storedSite.bodySite, arrow: storedSite.arrow } : null)
  );
  /** The place to send with a section: only one chosen here, so that no save rewrites a stored one. */
  function siteOf(key: EntryCategoryId): SiteRequest | null {
    if (key === "deviceEvent" && !deviceEventSiteKind) return null;
    return sites[key]?.zone ? sites[key] : null;
  }

  // A new bolus or carbs section with no amount is not saved: a blank stored as 0 would record a
  // dose or carbs nobody entered. One that holds something else needs an amount first.
  const bolusBlank = $derived(
    sections.bolus != null && !existingBolus?.id && !isEntered(sections.bolus.insulin)
  );
  const carbsBlank = $derived(
    sections.carbs != null && !existingCarbs?.id && !isEntered(sections.carbs.carbs)
  );
  const bolusIsNormal = $derived(
    (sections.bolus?.bolusType ?? BolusType.Normal) === BolusType.Normal
  );
  // The duration field is hidden for a Normal bolus, so what was entered in it does not count. A
  // stored bolus keeps the duration it has.
  const bolusDuration = $derived(
    bolusIsNormal ? existingBolus?.duration : sections.bolus?.duration
  );
  const bolusImmediateInsulin = $derived(
    sections.bolus?.bolusType === BolusType.Dual ? sections.bolus.immediateInsulin : undefined
  );
  const bolusKeepsInsulin = $derived(
    keepsInsulin(existingBolus ?? {}, sections.bolus?.insulinType)
  );
  const bolusInsulinContext = $derived(
    bolusKeepsInsulin ? existingBolus?.insulinContext : undefined
  );
  const bolusLosesActionTime = $derived.by(() => {
    const { dia, peak } = existingBolus?.insulinContext ?? {};
    return !bolusKeepsInsulin && (!!dia || !!peak);
  });
  const bolusIncomplete = $derived.by(() => {
    if (!bolusBlank || !sections.bolus) return false;
    const { programmed, delivered, insulinType, unabsorbed } = sections.bolus;
    return (
      !bolusIsNormal ||
      [bolusDuration, programmed, delivered, insulinType, unabsorbed].some(isEntered)
    );
  });
  const carbsIncomplete = $derived(carbsBlank && carbsPendingFoods.length > 0);

  const numberFields = $state<Partial<Record<EntryCategoryId, NumberFields>>>({});

  /** Why a section holds the save, or undefined when it does not. */
  function heldReason(key: EntryCategoryId): string[] | undefined {
    if (!canWriteEntryKind(key)) return undefined;
    const reasons = holdReasons(numberFields[key], missingFrom(key));
    return reasons.length > 0 ? reasons : undefined;
  }

  /** What a section still needs before it can be saved. */
  function missingFrom(key: EntryCategoryId): string | string[] | undefined {
    const record = recordOf(sections, key);
    if (!record) return undefined;
    if (!lacksAmount(record)) {
      return record.kind === "bolus" ? missingBolusParts(record.data, existingBolus) : undefined;
    }
    const stored = !!(storedRecord(key)?.id || possibleRecords[key]);
    if (!stored && key === "carbs" && carbsIncomplete) {
      return "Enter the carbs for these foods. You cannot save them without an amount.";
    }
    // A new bolus or carbs section that holds nothing at all is left out of the save.
    if (!stored && (key === "carbs" || (key === "bolus" && !bolusIncomplete))) return undefined;
    return missingAmountReason(record, stored);
  }

  const saveHeld = $derived(activeSectionKeys.some((key) => heldReason(key) !== undefined));

  const sectionsToSave = $derived(
    activeSectionKeys.filter((key) => {
      if (!canWriteEntryKind(key)) return false;
      if (key === "bolus") return !bolusBlank;
      if (key === "carbs") return !carbsBlank;
      if (key === "deviceEvent") return !deviceEventLocked;
      return true;
    })
  );
  const nothingToSave = $derived(sectionsToSave.length === 0 && removals.length === 0);

  /** The sections to show, a removed one as the line that says what the save deletes. */
  const shownKeys = $derived(
    Object.keys(sections)
      .filter(isEntryCategoryId)
      .filter((k) => sections[k] != null || removals.includes(k))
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

    savedRecords = {};
    possibleRecords = {};
    savedAs = {};
    sites = {};
    deletedIds = [];
    removals = [];
    taken = [];
    unsure = [];
    saveError = null;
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

      // The first record of each kind, which is the one `storedRecord` saves to
      for (const record of correlatedRecords) {
        if (fresh[record.kind] == null) populateSection(fresh, record);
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

  /** A section as the record it is sent as. */
  function recordOf(source: Sections, kind: EntryCategoryId): EntryRecord | undefined {
    switch (kind) {
      case "bolus":
        return source.bolus ? { kind, data: source.bolus } : undefined;
      case "carbs":
        return source.carbs ? { kind, data: source.carbs } : undefined;
      case "bgCheck":
        return source.bgCheck ? { kind, data: source.bgCheck } : undefined;
      case "note":
        return source.note ? { kind, data: source.note } : undefined;
      case "deviceEvent":
        return source.deviceEvent ? { kind, data: source.deviceEvent } : undefined;
      case "basalInjection":
        return source.basalInjection ? { kind, data: source.basalInjection } : undefined;
    }
  }

  /**
   * Adds a section, with the stored values when the dialog opened on a record of its kind. The
   * others start with the values their fields show, so that a second save sends what the first one
   * stored.
   */
  function addSection(key: EntryCategoryId) {
    const stored = openedRecord(key) ?? possibleRecords[key]?.sent;
    removals = removals.filter((kind) => kind !== key);
    if (stored) {
      populateSection(sections, stored);
    } else if (key === "bgCheck") {
      sections.bgCheck = { glucoseType: GlucoseType.Finger, units: ownGlucoseUnit() };
    } else if (key === "deviceEvent") {
      sections.deviceEvent = { eventType: DeviceEventType.SiteChange };
    } else {
      sections[key] = {};
    }
  }

  /** A section saved since the dialog opened stays: removing it would not take its record back. */
  const canRemoveSection = (key: EntryCategoryId) =>
    activeSectionCount > 1 && !savedRecords[key] && canWriteEntryKind(key);

  function removeSection(key: EntryCategoryId) {
    if (!canRemoveSection(key)) return;
    sections[key] = null;
    if (openedRecord(key)?.data.id || possibleRecords[key]) removals = [...removals, key];
  }

  /** The kinds whose requests take a correlation id. */
  const GROUPED_KINDS = ["bolus", "carbs", "basalInjection", "note"] as const;

  /**
   * The correlation id the sections of this dialog share: that of the entry it opened on, else the
   * one the server gave the first section it saved.
   */
  const groupId = $derived(
    [
      entry?.data,
      ...correlatedRecords.map((r) => r.data),
      ...GROUPED_KINDS.map((kind) => savedRecords[kind]),
    ]
      .map((record) => record?.correlationId)
      .find(isEntered)
  );

  /** The id a section must send: none when its record already has one, which the server keeps. */
  function correlationIdToSend(kind: (typeof GROUPED_KINDS)[number]): string | undefined {
    return storedRecord(kind)?.correlationId ? undefined : groupId;
  }

  /** The request that saves each section to its stored record. */
  const updateRequests = {
    bolus: () => ({
      ...toUpdateRequest.bolus({
        ...sections.bolus,
        mills: millsOf("bolus"),
        utcOffset: utcOffsetOf("bolus"),
        duration: bolusDuration,
        insulinContext: bolusInsulinContext,
      }),
      correlationId: correlationIdToSend("bolus"),
    }),
    carbs: () => ({
      ...toUpdateRequest.carbs({
        ...sections.carbs,
        mills: millsOf("carbs"),
        utcOffset: utcOffsetOf("carbs"),
      }),
      correlationId: correlationIdToSend("carbs"),
    }),
    bgCheck: () =>
      toUpdateRequest.bgCheck({
        ...sections.bgCheck,
        mills: millsOf("bgCheck"),
        utcOffset: utcOffsetOf("bgCheck"),
      }),
    note: () => ({
      ...toUpdateRequest.note({
        ...sections.note,
        mills: millsOf("note"),
        utcOffset: utcOffsetOf("note"),
      }),
      correlationId: correlationIdToSend("note"),
    }),
    deviceEvent: () =>
      toUpdateRequest.deviceEvent({
        ...sections.deviceEvent,
        mills: millsOf("deviceEvent"),
        utcOffset: utcOffsetOf("deviceEvent"),
      }),
    basalInjection: () => ({
      ...toUpdateRequest.basalInjection({
        ...sections.basalInjection,
        mills: millsOf("basalInjection"),
        utcOffset: utcOffsetOf("basalInjection"),
        units: sections.basalInjection?.units ?? 0,
      }),
      correlationId: correlationIdToSend("basalInjection"),
    }),
  };

  /** A record this dialog created is sent whole: it has shown no other value of it. */
  function unchangedOf(kind: EntryCategoryId): string[] {
    const opened = openedRecord(kind);
    return opened ? unchangedFields(updateRequests[kind](), opened) : [];
  }

  const formRefs = $derived<Record<EntryCategoryId, HTMLFormElement | null>>({
    bolus: bolusFormRef,
    carbs: carbsFormRef,
    bgCheck: bgCheckFormRef,
    note: noteFormRef,
    deviceEvent: deviceEventFormRef,
    basalInjection: basalInjectionFormRef,
  });

  interface Submitted {
    /** The record the section stored, if it stored one. */
    stored?: StoredRecord;
    /** Whether all of it worked. */
    complete: boolean;
    /** Whether the save failed in a way that can have stored the record all the same. */
    lost: boolean;
  }

  /** Settles the section being submitted. */
  let finishSection: (result: Submitted) => void = () => {};

  /** What each section held when all of it was saved, so that a second save skips it. */
  let savedAs: Partial<Record<EntryCategoryId, string>> = {};

  const contentOf = (key: EntryCategoryId) =>
    JSON.stringify([timestampOf(key), sections[key], siteOf(key)]);

  /** Whether a section is stored as it is shown, in the group of the other sections. */
  function isStored(key: EntryCategoryId): boolean {
    const grouped = GROUPED_KINDS.find((kind) => kind === key);
    return savedAs[key] === contentOf(key) && !(grouped && correlationIdToSend(grouped));
  }

  /**
   * Whether a record was stored or deleted since the last refresh of the page, or may have been:
   * the page then has to show what is stored.
   */
  let wroteRecord = false;

  async function handleSave() {
    isSaving = true;
    try {
      await saveSections();
      if (!saveError) await deleteRemoved();
      if (saveError) {
        toast.error(saveError);
        return;
      }
    } finally {
      isSaving = false;
    }
    toast.success(isEditing ? "Entry updated" : "Entry created");
    setOpen(false);
  }

  async function saveSections() {
    saveError = null;
    // One after the other, so that each section can send the id the one before it was given. New
    // records go first: the server gives an id when it creates a record, not when it updates one.
    const isCreate = (key: EntryCategoryId) => !storedRecord(key)?.id;
    const keys = [
      ...sectionsToSave.filter(isCreate),
      ...sectionsToSave.filter((key) => !isCreate(key)),
    ];
    for (const key of keys) {
      if (isStored(key)) continue;
      await tick();
      const form = formRefs[key];
      if (!form) {
        saveError ??= "Nocturne did not save all sections.";
        continue;
      }
      const content = contentOf(key);
      delete savedAs[key];
      const creates = !storedRecord(key)?.id;
      const sent = recordOf($state.snapshot(sections), key);
      const id = newRecordIds[key];
      const opened = openedRecord(key);
      const forgetSent = opened && noteSent(updateRequests[key](), opened);
      const { stored, complete, lost } = await new Promise<Submitted>((resolve) => {
        finishSection = resolve;
        form.requestSubmit();
      });
      if (!stored && !lost) forgetSent?.();
      if (stored) {
        savedRecords[key] = stored;
        delete possibleRecords[key];
      } else if (creates && lost && sent) {
        wroteRecord = true;
        realtimeStore?.noteTreatmentWrite();
        possibleRecords[key] = { stored: { kind: key, id, amount: amountOf(sent) }, sent };
      }
      if (complete) savedAs[key] = content;
    }
  }

  /**
   * Deletes the records of the removed sections. Runs last, so that a save that fails deletes
   * nothing.
   */
  async function deleteRemoved() {
    const records = removals.map(removedEntry).filter((record) => record !== undefined);
    const outcome = await deleteEntries(records, unsure);
    unsure = outcome.unsure;
    noteDeleted(outcome);
    saveError = outcome.error;
  }

  /** Takes deleted records out of the dialog, so that no later save writes to them. */
  function noteDeleted({ gone: records, taken }: Deletion) {
    const ids = records.map((record) => record.id);
    for (const { kind, id } of records) {
      const wasPossible = possibleRecords[kind]?.stored.id === id;
      // One that was never stored keeps its id: its create can still arrive, and a new id would then
      // store it twice.
      const wasStored = !wasPossible || taken.some((record) => record.id === id);
      if (storedRecord(kind)?.id === id || (wasPossible && wasStored)) sections[kind] = null;
      if (wasPossible && wasStored) delete possibleRecords[kind];
      if (savedRecords[kind]?.id === id) delete savedRecords[kind];
      delete savedAs[kind];
      // The server refuses a create under the id of a deleted record.
      if (wasStored && newRecordIds[kind] === id) {
        newRecordIds[kind] = randomUUID();
        attempted = attempted.filter((k) => k !== kind);
      }
      if (wasPossible || openedRecord(kind)?.data.id === id)
        removals = removals.filter((k) => k !== kind);
    }
    deletedIds = [...deletedIds, ...ids];
    if (records.length === 0 && unsure.length === 0) return;
    wroteRecord = true;
    realtimeStore?.noteTreatmentWrite();
  }

  // One refresh once the dialog is closed, however it was closed, and no save is still running. A
  // refresh that cannot reach the server makes SvelteKit reload the page or show its error page,
  // which in an open dialog would lose the sections not saved yet.
  $effect(() => {
    if (open || busy() || !wroteRecord) return;
    wroteRecord = false;
    void refreshPage();
  });

  /**
   * Opens or closes the dialog. It stays open during a save or a delete: its parent drops the entry
   * when it closes, and a section still to be saved would then create a record instead of updating
   * one.
   */
  function setOpen(next: boolean) {
    if (busy()) return;
    open = next;
    if (next) return;
    onClose();
    if (taken.length === 0) return;
    offerUndo(taken, realtimeStore);
    taken = [];
  }

  const bolusSubmission = useSubmission({ fallback: "Failed to save bolus" });
  const carbsSubmission = useSubmission({ fallback: "Failed to save carb intake" });
  const bgCheckSubmission = useSubmission({ fallback: "Failed to save BG check" });
  const noteSubmission = useSubmission({ fallback: "Failed to save note" });
  const deviceEventSubmission = useSubmission({ fallback: "Failed to save device event" });
  const basalInjectionSubmission = useSubmission({ fallback: "Failed to save basal injection" });

  async function saveSection(
    section: Submission,
    submit: () => Promise<boolean> & { updates: () => Promise<boolean> },
    result: () => unknown,
    failure: string,
    onSaved?: (id: string) => void | Promise<void>
  ) {
    let stored: StoredRecord | undefined;
    let complete = false;
    let lost = false;
    try {
      let saved: unknown;
      await section.run(
        async () => {
          try {
            return await submit().updates();
          } catch (err) {
            lost = mayHaveWorked(err);
            throw err;
          }
        },
        async () => {
          saved = result();
          if (!saved) return false;
          wroteRecord = true;
          realtimeStore?.noteTreatmentWrite();
          const id = isRecord(saved) ? nonEmptyString(saved.id) : undefined;
          if (!isRecord(saved) || !id) return;
          const amount = saved.insulin ?? saved.carbs ?? saved.units;
          stored = {
            id,
            amount: typeof amount === "number" ? amount : undefined,
            correlationId: nonEmptyString(saved.correlationId),
            duration: typeof saved.duration === "number" ? saved.duration : undefined,
            immediateInsulin:
              typeof saved.immediateInsulin === "number" ? saved.immediateInsulin : undefined,
            insulinType: nonEmptyString(saved.insulinType),
            insulinContext: isRecord(saved.insulinContext) ? saved.insulinContext : undefined,
          };
          await onSaved?.(id);
        }
      );
      complete = !section.error && stored !== undefined;
      if (section.error || !saved) {
        const reason = section.error ?? failure;
        saveError = saveError ? `${saveError} ${reason}` : reason;
      }
    } finally {
      finishSection({ stored, complete, lost });
    }
  }

  async function handleDelete() {
    if (busy()) return;
    isDeleting = true;
    let error: string | null;
    try {
      const outcome = await deleteEntries(deletable, unsure);
      unsure = outcome.unsure;
      taken.push(...outcome.taken);
      noteDeleted(outcome);
      error = outcome.error;
    } finally {
      isDeleting = false;
    }
    if (error) {
      toast.error(error);
      return;
    }
    if (taken.length === 0) toast.success("This entry is not stored.");
    setOpen(false);
  }
</script>

<!-- Hidden bolus form -->
{#if sections.bolus != null}
  {@const correlationId = correlationIdToSend("bolus")}
  <form
    bind:this={bolusFormRef}
    class="hidden"
    {...activeBolusForm.enhance(({ submit }) =>
      saveSection(bolusSubmission, submit, () => activeBolusForm.result, "Failed to save bolus")
    )}
  >
    {#if existingBolus?.id}
      <input {...updateBolusForm.fields.id.as("hidden", existingBolus.id)} />
      <RequestFields
        fields={updateBolusForm.fields.request}
        request={{ ...updateRequests.bolus(), unchanged: unchangedOf("bolus") }}
      />
    {:else}
      <input {...createBolusForm.fields.timestamp.as("hidden", timestampOf("bolus"))} />
      <input
        {...createBolusForm.fields.utcOffset.as(
          "hidden",
          utcOffsetAt(millsOf("bolus"), zone.current)
        )}
      />
      {#if correlationId}
        <input {...createBolusForm.fields.correlationId.as("hidden", correlationId)} />
      {/if}
      <input {...createBolusForm.fields.insulin.as("hidden", sections.bolus?.insulin ?? 0)} />
      <input
        {...createBolusForm.fields.bolusType.as(
          "hidden",
          sections.bolus?.bolusType ?? BolusType.Normal
        )}
      />
      {#if bolusDuration != null}
        <input {...createBolusForm.fields.duration.as("hidden", bolusDuration)} />
      {/if}
      {#if bolusImmediateInsulin != null}
        <input {...createBolusForm.fields.immediateInsulin.as("hidden", bolusImmediateInsulin)} />
      {/if}
      {#if sections.bolus?.programmed != null}
        <input {...createBolusForm.fields.programmed.as("hidden", sections.bolus.programmed)} />
      {/if}
      {#if sections.bolus?.delivered != null}
        <input {...createBolusForm.fields.delivered.as("hidden", sections.bolus.delivered)} />
      {/if}
      {#if sections.bolus?.insulinType}
        <input {...createBolusForm.fields.insulinType.as("hidden", sections.bolus.insulinType)} />
      {/if}
      {#if sections.bolus?.unabsorbed != null}
        <input {...createBolusForm.fields.unabsorbed.as("hidden", sections.bolus.unabsorbed)} />
      {/if}
      {@const site = siteOf("bolus")}
      {#if site?.zone}
        <input {...createBolusForm.fields.site.zone.as("hidden", site.zone)} />
      {/if}
      <input {...createBolusForm.fields.recordId.as("hidden", newRecordIds.bolus)} />
      <input {...createBolusForm.fields.isRepeat.as("hidden", attempted.includes("bolus"))} />
    {/if}
  </form>
{/if}

<!-- Hidden carbs form -->
{#if sections.carbs != null}
  {@const correlationId = correlationIdToSend("carbs")}
  <form
    bind:this={carbsFormRef}
    class="hidden"
    {...activeCarbsForm.enhance(({ submit }) =>
      saveSection(
        carbsSubmission,
        submit,
        () => activeCarbsForm.result,
        "Failed to save carb intake",
        async (id) => {
          while (carbsPendingFoods.length > 0) {
            await addCarbIntakeFood({ id, request: carbsPendingFoods[0].request });
            carbsPendingFoods = carbsPendingFoods.slice(1);
          }
        }
      )
    )}
  >
    {#if existingCarbs?.id}
      <input {...updateCarbIntakeForm.fields.id.as("hidden", existingCarbs.id)} />
      <RequestFields
        fields={updateCarbIntakeForm.fields.request}
        request={{ ...updateRequests.carbs(), unchanged: unchangedOf("carbs") }}
      />
    {:else}
      <input {...createCarbIntakeForm.fields.timestamp.as("hidden", timestampOf("carbs"))} />
      <input
        {...createCarbIntakeForm.fields.utcOffset.as(
          "hidden",
          utcOffsetAt(millsOf("carbs"), zone.current)
        )}
      />
      {#if correlationId}
        <input {...createCarbIntakeForm.fields.correlationId.as("hidden", correlationId)} />
      {/if}
      <input {...createCarbIntakeForm.fields.carbs.as("hidden", sections.carbs?.carbs ?? 0)} />
      {#if sections.carbs?.carbTime != null}
        <input {...createCarbIntakeForm.fields.carbTime.as("hidden", sections.carbs.carbTime)} />
      {/if}
      {#if sections.carbs?.absorptionTime != null}
        <input
          {...createCarbIntakeForm.fields.absorptionTime.as(
            "hidden",
            sections.carbs.absorptionTime
          )}
        />
      {/if}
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
        "Failed to save BG check"
      )
    )}
  >
    {#if existingBGCheck?.id}
      <input {...updateBGCheckForm.fields.id.as("hidden", existingBGCheck.id)} />
      <RequestFields
        fields={updateBGCheckForm.fields.request}
        request={{ ...updateRequests.bgCheck(), unchanged: unchangedOf("bgCheck") }}
      />
    {:else}
      <input {...createBGCheckForm.fields.timestamp.as("hidden", timestampOf("bgCheck"))} />
      <input
        {...createBGCheckForm.fields.utcOffset.as(
          "hidden",
          utcOffsetAt(millsOf("bgCheck"), zone.current)
        )}
      />
      <input {...createBGCheckForm.fields.glucose.as("hidden", sections.bgCheck?.glucose ?? 0)} />
      <input
        {...createBGCheckForm.fields.glucoseType.as(
          "hidden",
          sections.bgCheck?.glucoseType ?? GlucoseType.Finger
        )}
      />
      <input
        {...createBGCheckForm.fields.units.as(
          "hidden",
          sections.bgCheck?.units ?? GlucoseUnit.MgDl
        )}
      />
      <input {...createBGCheckForm.fields.recordId.as("hidden", newRecordIds.bgCheck)} />
      <input {...createBGCheckForm.fields.isRepeat.as("hidden", attempted.includes("bgCheck"))} />
    {/if}
  </form>
{/if}

<!-- Hidden note form -->
{#if sections.note != null}
  {@const correlationId = correlationIdToSend("note")}
  <form
    bind:this={noteFormRef}
    class="hidden"
    {...activeNoteForm.enhance(({ submit }) =>
      saveSection(noteSubmission, submit, () => activeNoteForm.result, "Failed to save note")
    )}
  >
    {#if existingNote?.id}
      <input {...updateNoteForm.fields.id.as("hidden", existingNote.id)} />
      <RequestFields
        fields={updateNoteForm.fields.request}
        request={{ ...updateRequests.note(), unchanged: unchangedOf("note") }}
      />
    {:else}
      {#if correlationId}
        <input {...createNoteForm.fields.correlationId.as("hidden", correlationId)} />
      {/if}
      <input {...createNoteForm.fields.timestamp.as("hidden", timestampOf("note"))} />
      <input
        {...createNoteForm.fields.utcOffset.as(
          "hidden",
          utcOffsetAt(millsOf("note"), zone.current)
        )}
      />
      <input {...createNoteForm.fields.text.as("hidden", sections.note?.text ?? "")} />
      <input
        {...createNoteForm.fields.isAnnouncement.as(
          "hidden",
          sections.note?.isAnnouncement ?? false
        )}
      />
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
        "Failed to save device event"
      )
    )}
  >
    {#if existingDeviceEvent?.id}
      <input {...updateDeviceEventForm.fields.id.as("hidden", existingDeviceEvent.id)} />
      <RequestFields
        fields={updateDeviceEventForm.fields.request}
        request={{ ...updateRequests.deviceEvent(), unchanged: unchangedOf("deviceEvent") }}
      />
      {@const site = siteOf("deviceEvent")}
      {#if site?.zone}
        <input {...updateDeviceEventForm.fields.request.site.zone.as("hidden", site.zone)} />
        {#if site.arrow}
          <input {...updateDeviceEventForm.fields.request.site.arrow.as("hidden", site.arrow)} />
        {/if}
      {/if}
    {:else}
      <input {...createDeviceEventForm.fields.timestamp.as("hidden", timestampOf("deviceEvent"))} />
      <input
        {...createDeviceEventForm.fields.utcOffset.as(
          "hidden",
          utcOffsetAt(millsOf("deviceEvent"), zone.current)
        )}
      />
      <input
        {...createDeviceEventForm.fields.eventType.as(
          "hidden",
          sections.deviceEvent?.eventType ?? DeviceEventType.SiteChange
        )}
      />
      {#if sections.deviceEvent?.notes}
        <input {...createDeviceEventForm.fields.notes.as("hidden", sections.deviceEvent.notes)} />
      {/if}
      {@const site = siteOf("deviceEvent")}
      {#if site?.zone}
        <input {...createDeviceEventForm.fields.site.zone.as("hidden", site.zone)} />
        {#if site.arrow}
          <input {...createDeviceEventForm.fields.site.arrow.as("hidden", site.arrow)} />
        {/if}
      {/if}
      <input {...createDeviceEventForm.fields.recordId.as("hidden", newRecordIds.deviceEvent)} />
      <input
        {...createDeviceEventForm.fields.isRepeat.as("hidden", attempted.includes("deviceEvent"))}
      />
    {/if}
  </form>
{/if}

<!-- Hidden basal injection form -->
{#if sections.basalInjection != null}
  {@const correlationId = correlationIdToSend("basalInjection")}
  <form
    bind:this={basalInjectionFormRef}
    class="hidden"
    {...activeBasalInjectionForm.enhance(({ submit }) =>
      saveSection(
        basalInjectionSubmission,
        submit,
        () => activeBasalInjectionForm.result,
        "Failed to save basal injection"
      )
    )}
  >
    {#if existingBasalInjection?.id}
      <input {...updateBasalInjectionForm.fields.id.as("hidden", existingBasalInjection.id)} />
      <RequestFields
        fields={updateBasalInjectionForm.fields.request}
        request={{ ...updateRequests.basalInjection(), unchanged: unchangedOf("basalInjection") }}
      />
    {:else}
      <input
        {...createBasalInjectionForm.fields.timestamp.as("hidden", timestampOf("basalInjection"))}
      />
      <input
        {...createBasalInjectionForm.fields.utcOffset.as(
          "hidden",
          utcOffsetAt(millsOf("basalInjection"), zone.current)
        )}
      />
      {#if correlationId}
        <input {...createBasalInjectionForm.fields.correlationId.as("hidden", correlationId)} />
      {/if}
      {#if sections.basalInjection?.insulinContext?.patientInsulinId}
        <input
          {...createBasalInjectionForm.fields.patientInsulinId.as(
            "hidden",
            sections.basalInjection.insulinContext.patientInsulinId
          )}
        />
      {/if}
      <input
        {...createBasalInjectionForm.fields.units.as("hidden", sections.basalInjection?.units ?? 0)}
      />
      {#if sections.basalInjection?.notes}
        <input
          {...createBasalInjectionForm.fields.notes.as("hidden", sections.basalInjection.notes)}
        />
      {/if}
      {@const site = siteOf("basalInjection")}
      {#if site?.zone}
        <input {...createBasalInjectionForm.fields.site.zone.as("hidden", site.zone)} />
      {/if}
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
  <Sheet.Root bind:open={() => open, setOpen}>
    <Sheet.Content side="bottom" class="max-h-[90vh] overflow-y-auto p-6">
      {@render dialogBody()}
    </Sheet.Content>
  </Sheet.Root>
{:else}
  <Dialog.Root bind:open={() => open, setOpen}>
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
    <!-- A change made during a save would not be in it. The forms that are sent are outside. -->
    <div class="space-y-4" inert={busy()}>
      <!-- Shared Timestamp -->
      <div class="space-y-1.5">
        <Label for="entry-timestamp">Date & time</Label>
        <Input
          id="entry-timestamp"
          type="datetime-local"
          value={clockInputValue(mills, zone.current)}
          onchange={(e: Event & { currentTarget: HTMLInputElement }) => {
            const at = clockInputMills(e.currentTarget.value, zone.current);
            if (!Number.isNaN(at)) mills = at;
          }}
        />
        {#if zone.current}
          <TimeZoneLine />
        {/if}
      </div>

      {#if isEditing && sourceDisplayName}
        <div class="flex items-center gap-2 text-sm">
          <span class="text-muted-foreground">Source:</span>
          <span class="font-medium">{sourceDisplayName}</span>
        </div>
      {/if}

      <Separator />

      <!-- Active Sections -->
      {#each shownKeys as key, i (key)}
        {@const removed = removedEntry(key)}
        {#if i > 0}
          <Separator />
        {/if}

        {#if removed}
          <div class="flex items-center justify-between gap-2 text-sm">
            <p role="status">{removalText(removed)}</p>
            <Button type="button" variant="outline" size="sm" onclick={() => addSection(key)}>
              Keep
            </Button>
          </div>
        {:else}
          <div
            class="space-y-4"
            inert={!canWriteEntryKind(key)}
            {@attach readNumberFields((fields) => (numberFields[key] = fields))}
          >
            {#if key === "bolus" && sections.bolus != null}
              <BolusSection
                bind:bolus={sections.bolus}
                typeLocked={!!existingBolus?.id}
                losesActionTime={bolusLosesActionTime}
                onRemove={canRemoveSection("bolus") ? () => removeSection("bolus") : undefined}
              />
              {#if asksInjectionSite && !existingBolus?.id}
                <SitePicker
                  kind={SitePlacementKind.Injection}
                  bind:value={() => sites.bolus ?? null, (site) => (sites.bolus = site)}
                />
              {/if}
            {:else if key === "carbs" && sections.carbs != null}
              <CarbIntakeSection
                bind:carbIntake={sections.carbs}
                carbIntakeId={carbsPendingFoods.length > 0 ? undefined : existingCarbs?.id}
                bind:pendingFoods={carbsPendingFoods}
                onRemove={canRemoveSection("carbs") ? () => removeSection("carbs") : undefined}
              />
            {:else if key === "bgCheck" && sections.bgCheck != null}
              <BGCheckSection
                bind:bgCheck={sections.bgCheck}
                onRemove={canRemoveSection("bgCheck") ? () => removeSection("bgCheck") : undefined}
              />
            {:else if key === "note" && sections.note != null}
              <NoteSection
                bind:note={sections.note}
                onRemove={canRemoveSection("note") ? () => removeSection("note") : undefined}
              />
            {:else if key === "deviceEvent" && sections.deviceEvent != null}
              <DeviceEventSection
                bind:deviceEvent={sections.deviceEvent}
                siteKind={deviceEventSiteKind}
                bind:site={() => deviceEventSite, (site) => (sites.deviceEvent = site)}
                {storedSite}
                onRemove={
                  canRemoveSection("deviceEvent") ? () => removeSection("deviceEvent") : undefined
                }
              />
            {:else if key === "basalInjection" && sections.basalInjection != null}
              <BasalInjectionSection
                bind:injection={sections.basalInjection}
                mills={millsOf("basalInjection")}
                utcOffset={utcOffsetOf("basalInjection")}
                onRemove={
                  canRemoveSection("basalInjection")
                    ? () => removeSection("basalInjection")
                    : undefined
                }
              />
              {#if asksInjectionSite && !existingBasalInjection?.id}
                <SitePicker
                  kind={SitePlacementKind.Injection}
                  bind:value={
                    () => sites.basalInjection ?? null, (site) => (sites.basalInjection = site)
                  }
                />
              {/if}
            {/if}
            <!-- An alert is announced each time it appears, so it waits until the field is left. -->
            <FormError issues={numberFields[key]?.typing ? undefined : heldReason(key)} />
          </div>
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
    </div>

    {#if saveError && Object.keys(savedRecords).length > 0}
      <p role="status" class="text-sm text-muted-foreground">
        Nocturne saved some of these sections. Save again to finish.
      </p>
    {:else if nothingToSave && !deviceEventLocked && !saveHeld && locked.length === 0}
      <p class="text-sm text-muted-foreground">Enter an amount to save.</p>
    {/if}

    {#each countingApps as app (app)}
      <p class="text-sm text-muted-foreground">
        {app} still counts a dose or carbs that you delete here.
      </p>
    {/each}

    {#if locked.length > 0}
      <p class="text-sm text-muted-foreground">{lockedText(locked)}</p>
    {/if}

    <!-- Footer -->
    <Dialog.Footer class="gap-2">
      {#if deletable.length > 0}
        <Button
          type="button"
          variant="destructive"
          onclick={handleDelete}
          disabled={busy()}
          class="mr-auto"
        >
          {#if isDeleting}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Deleting...
          {:else}
            <Trash2 class="mr-2 h-4 w-4" />
            Delete
          {/if}
        </Button>
      {/if}
      <Button type="button" variant="outline" onclick={() => setOpen(false)} disabled={busy()}>
        Cancel
      </Button>
      <Button
        type="button"
        onclick={handleSave}
        disabled={busy() || formsPending || nothingToSave || saveHeld}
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
