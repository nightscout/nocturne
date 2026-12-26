<script lang="ts">
  import { page } from "$app/state";
  import { toast } from "svelte-sonner";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { resolve } from "$app/paths";
  import { labelFor } from "#lib/components/ui/enum-value.js";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import Cpu from "@lucide/svelte/icons/cpu";
  import Activity from "@lucide/svelte/icons/activity";
  import Droplets from "@lucide/svelte/icons/droplets";
  import Syringe from "@lucide/svelte/icons/syringe";
  import PenLine from "@lucide/svelte/icons/pen-line";
  import Upload from "@lucide/svelte/icons/upload";
  import Plus from "@lucide/svelte/icons/plus";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Save from "@lucide/svelte/icons/save";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import Star from "@lucide/svelte/icons/star";
  import ChevronUp from "@lucide/svelte/icons/chevron-up";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import {
    type PatientDevice,
    type DiscoveredSource,
    type DeviceCatalogEntry,
    DeviceCategory,
    AidAlgorithm,
    PrimaryCgmState,
  } from "#lib/api/index.js";
  import { deviceCategoryLabels, aidAlgorithmLabels } from "./labels.svelte";
  import { DeviceListState } from "./state.svelte";
  import { FormError, describeSubmitError, useSubmission } from "#lib/forms/index.js";
  import { EmptyState, ReadFailed, ReadPending } from "#lib/components/shared/index.js";
  import DeviceNameCombobox from "./DeviceNameCombobox.svelte";
  import { trackerNote } from "./device-catalog.svelte.js";
  import UsageDateFields from "./UsageDateFields.svelte";
  import { endsBeforeStart } from "./usage-dates";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    /** "inline" = wizard-style card forms, "dialog" = settings-style dialog CRUD */
    variant?: "inline" | "dialog";
  }

  let { variant = "dialog" }: Props = $props();

  const canWrite = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "devices.readwrite")
  );

  const sensorChangeSettingsHref = resolve("/(authenticated)/settings/data-quality");

  const deviceList = new DeviceListState();
  const inlineSubmission = useSubmission();
  const dialogSubmission = useSubmission();

  // ── Category icons (for inline variant) ─────────────────────────

  const categoryIcons: Record<string, typeof Cpu> = {
    [DeviceCategory.InsulinPump]: Cpu,
    [DeviceCategory.CGM]: Activity,
    [DeviceCategory.GlucoseMeter]: Droplets,
    [DeviceCategory.InsulinPen]: Syringe,
    [DeviceCategory.SmartPen]: PenLine,
    [DeviceCategory.Uploader]: Upload,
  };

  // ── Helpers ──────────────────────────────────────────────────────

  function formatDate(date: Date | string | undefined): string {
    if (!date) return "";
    const d = new Date(date);
    return formatMediumDate(d);
  }

  // ── Inline variant state ────────────────────────────────────────

  let showInlineForm = $state(false);
  let inlineCategory = $state("");
  let inlineManufacturer = $state("");
  let inlineModel = $state("");
  let inlineCatalogId = $state("");
  let inlineAidAlgorithm = $state("");

  const inlineEntry = $derived(deviceList.catalog.find((e) => e.id === inlineCatalogId));

  function pickInline(entry: DeviceCatalogEntry) {
    inlineCatalogId = entry.id ?? "";
    inlineCategory = entry.category ?? inlineCategory;
    inlineManufacturer = entry.manufacturer ?? "";
    inlineModel = entry.name ?? "";
  }

  function nameInline(name: string) {
    inlineCatalogId = "";
    inlineModel = name;
  }

  let showInlineAid = $derived(inlineCategory === DeviceCategory.InsulinPump);
  let canAddInline = $derived(
    inlineCategory !== "" && inlineManufacturer.trim() !== "" && inlineModel.trim() !== ""
  );

  function resetInlineForm() {
    inlineCategory = "";
    inlineManufacturer = "";
    inlineModel = "";
    inlineCatalogId = "";
    inlineAidAlgorithm = "";
    showInlineForm = false;
    inlineSubmission.clear();
  }

  // ── Dialog variant state ────────────────────────────────────────

  let dialogOpen = $state(false);
  let editing = $state<PatientDevice | null>(null);
  let toDelete = $state.raw<PatientDevice | null>(null);
  let isDeleting = $state(false);
  let deleteError = $state<string | null>(null);

  let deviceCategory = $state<string>(DeviceCategory.InsulinPump);
  let deviceManufacturer = $state("");
  let deviceModel = $state("");
  let deviceCatalogId = $state("");
  let deviceAidAlgorithm = $state<string>("");
  let deviceSerialNumber = $state("");
  let deviceStartDate = $state("");
  let deviceEndDate = $state("");
  let deviceIsCurrent = $state(true);
  let deviceNotes = $state("");

  let showAidAlgorithm = $derived(deviceCategory === DeviceCategory.InsulinPump);

  const dialogEntry = $derived(deviceList.catalog.find((e) => e.id === deviceCatalogId));

  function pickDialog(entry: DeviceCatalogEntry) {
    deviceCatalogId = entry.id ?? "";
    deviceCategory = entry.category ?? deviceCategory;
    deviceManufacturer = entry.manufacturer ?? "";
    deviceModel = entry.name ?? "";
  }

  function nameDialog(name: string) {
    deviceCatalogId = "";
    deviceModel = name;
  }

  const activeForm = $derived(editing?.id ? deviceList.updateForm : deviceList.createForm);
  const dialogSaving = $derived(!!deviceList.createForm.pending || !!deviceList.updateForm.pending);
  // updateDevice's schema is { id, request: PatientDeviceSchema } — fields must nest under "request."
  // for SvelteKit's dot-path form parsing; createDevice's schema is flat.
  // updateDevice takes the record's fields under `request`; createDevice takes them flat.
  const deviceFields = $derived(
    editing?.id ? deviceList.updateForm.fields.request : deviceList.createForm.fields
  );

  function openDialog(device?: PatientDevice) {
    if (device) {
      editing = device;
      deviceCategory = device.deviceCategory ?? DeviceCategory.InsulinPump;
      deviceManufacturer = device.manufacturer ?? "";
      deviceModel = device.model ?? "";
      deviceCatalogId = device.catalogId ?? "";
      deviceAidAlgorithm = device.aidAlgorithm ?? "";
      deviceSerialNumber = device.serialNumber ?? "";
      deviceStartDate = device.startDate
        ? new Date(device.startDate).toISOString().split("T")[0]
        : "";
      deviceEndDate = device.endDate ? new Date(device.endDate).toISOString().split("T")[0] : "";
      deviceIsCurrent = device.isCurrent ?? true;
      deviceNotes = device.notes ?? "";
    } else {
      editing = null;
      deviceCategory = DeviceCategory.InsulinPump;
      deviceManufacturer = "";
      deviceModel = "";
      deviceCatalogId = "";
      deviceAidAlgorithm = "";
      deviceSerialNumber = "";
      deviceStartDate = "";
      deviceEndDate = "";
      deviceIsCurrent = true;
      deviceNotes = "";
    }
    dialogSubmission.clear();
    dialogOpen = true;
  }

  function deviceName(device: PatientDevice): string {
    return [device.manufacturer, device.model].filter(Boolean).join(" ") || "Unknown device";
  }

  function askToDelete(device: PatientDevice) {
    deleteError = null;
    toDelete = device;
  }

  // The reader can cancel while a delete runs, and ask to delete another device. A delete then
  // changes only the dialog it was started from.
  async function handleDelete() {
    const deleted = toDelete;
    if (!deleted?.id) return;
    isDeleting = true;
    deleteError = null;
    try {
      await deviceList.remove(deleted.id);
      if (toDelete === deleted) toDelete = null;
    } catch (err) {
      const reason = describeSubmitError(err, "Failed to delete the device.");
      if (toDelete === deleted) deleteError = reason;
      else toast.error(`Failed to delete ${deviceName(deleted)}`, { description: reason });
    } finally {
      isDeleting = false;
    }
  }

  // ── Rank reordering ─────────────────────────────────────────────

  /**
   * Moves the device at {@link index} one slot toward the front (-1) or back (+1) and persists the
   * order.
   */
  async function moveDevice(index: number, direction: -1 | 1) {
    const ids = deviceList.items.map((d) => d.id).filter((id): id is string => !!id);
    const target = index + direction;
    if (target < 0 || target >= ids.length) return;
    [ids[index], ids[target]] = [ids[target], ids[index]];
    await deviceList.reorder(ids);
  }

  /** Whether a CGM can take this place: none goes before the primary, which the server keeps first. */
  function canMove(index: number, direction: -1 | 1): boolean {
    const devices = deviceList.items;
    const [before, after] = [devices[index], devices[index + direction]];
    if (!after) return false;
    const passed = direction === 1 ? before : after;
    const passes = direction === 1 ? after : before;
    return !(passed.id === deviceList.primaryId && passes.deviceCategory === DeviceCategory.CGM);
  }

  // ── Primary CGM ─────────────────────────────────────────────────

  let toName = $state.raw<PatientDevice | null>(null);
  let isNaming = $state(false);
  let namingError = $state<string | null>(null);

  const primary = $derived(deviceList.primary);
  const nextPrimaries = $derived(
    primary?.state === PrimaryCgmState.NotInUse
      ? deviceList.items.filter((d) => d.id && primary.cgmsInUse?.includes(d.id))
      : []
  );

  function canBePrimary(device: PatientDevice): boolean {
    return (
      !!device.id && device.id !== deviceList.primaryId && !!primary?.cgmsInUse?.includes(device.id)
    );
  }

  function askToName(device: PatientDevice) {
    namingError = null;
    toName = device;
  }

  async function namePrimary(id: string | null) {
    isNaming = true;
    namingError = null;
    try {
      await deviceList.namePrimary(id);
      toName = null;
    } catch (err) {
      const reason = describeSubmitError(err, "We could not change the primary CGM.");
      if (toName) namingError = reason;
      else toast.error("We could not change the primary CGM.", { description: reason });
    } finally {
      isNaming = false;
    }
  }

  // ── Discovered sources ──────────────────────────────────────────

  function formatLastSeen(value: string | Date | null | undefined): string {
    if (!value) return "";
    return formatMediumDate(value);
  }

  /**
   * Opens the device dialog pre-filled from a discovered source as a CGM. The user sets the usage
   * dates before saving; registration back-stamps the source's readings within that window.
   */
  function registerDiscovered(source: DiscoveredSource) {
    openDialog();
    deviceCategory = DeviceCategory.CGM;
    deviceModel = source.device ?? source.dataSource ?? "";
  }
</script>

{#if variant === "inline"}
  <!-- ── Inline variant (wizard-style) ─────────────────────────── -->

  {#if deviceList.failed}
    <ReadFailed compact message="Could not load the devices. Reload the page to try again." />
  {:else if deviceList.pending}
    <ReadPending />
  {:else if deviceList.items.length > 0}
    <div class="space-y-3">
      {#each deviceList.items as device (device.id)}
        <Card.Root>
          <Card.Header class="flex flex-row items-center gap-3 py-3">
            <div class="flex h-9 w-9 shrink-0 items-center justify-center rounded-md bg-muted">
              {#if device.deviceCategory && categoryIcons[device.deviceCategory]}
                {@const Icon = categoryIcons[device.deviceCategory]}
                <Icon class="h-4 w-4" />
              {:else}
                <Cpu class="h-4 w-4" />
              {/if}
            </div>
            <div class="flex-1 min-w-0">
              <Card.Title class="text-sm font-medium">
                {deviceName(device)}
              </Card.Title>
              <Card.Description size="sm">
                {device.deviceCategory
                  ? (deviceCategoryLabels()[device.deviceCategory] ?? device.deviceCategory)
                  : "Unknown category"}
                {#if device.aidAlgorithm && device.aidAlgorithm !== AidAlgorithm.None}
                  &middot; {aidAlgorithmLabels()[device.aidAlgorithm] ?? device.aidAlgorithm}
                {/if}
              </Card.Description>
            </div>
            {#if device.id}
              <Button
                variant="ghost-destructive"
                size="icon"
                class="shrink-0"
                aria-label="Delete {deviceName(device)}"
                onclick={() => askToDelete(device)}
              >
                <Trash2 class="h-4 w-4" />
              </Button>
            {/if}
          </Card.Header>
        </Card.Root>
      {/each}
    </div>
  {/if}

  {#if showInlineForm}
    <Card.Root>
      <Card.Header>
        <Card.Title class="text-sm">Add a device</Card.Title>
      </Card.Header>
      <form
        {...deviceList.createForm.enhance(async ({ submit }) => {
          await inlineSubmission.run(submit, () => {
            if (deviceList.createForm.result) resetInlineForm();
          });
        })}
      >
        <Card.Content class="@container space-y-4">
          <FormError issues={inlineSubmission.error} />
          <div class="grid gap-4 @sm:grid-cols-2">
            <div class="space-y-2 @sm:col-span-2">
              <Label for="device-name-inline">Device</Label>
              <DeviceNameCombobox
                id="device-name-inline"
                catalog={deviceList.catalog}
                value={inlineModel}
                catalogId={inlineCatalogId}
                onPick={pickInline}
                onCustom={nameInline}
              />
              <input {...deviceList.createForm.fields.model.as("hidden", inlineModel)} />
              {#if inlineCatalogId}
                <input {...deviceList.createForm.fields.catalogId.as("hidden", inlineCatalogId)} />
              {/if}
              {#if trackerNote(inlineEntry)}
                <p class="text-xs text-muted-foreground">{trackerNote(inlineEntry)}</p>
              {/if}
            </div>

            <div class="space-y-2">
              <Label for="device-category">Device category</Label>
              <Select.Root
                type="single"
                name={deviceList.createForm.fields.deviceCategory.as("select").name}
                bind:value={inlineCategory}
                onValueChange={(v: string) => {
                  if (inlineEntry && inlineEntry.category !== v) inlineCatalogId = "";
                }}
              >
                <Select.Trigger id="device-category">
                  {inlineCategory
                    ? (labelFor(deviceCategoryLabels(), inlineCategory) ?? inlineCategory)
                    : "Select category"}
                </Select.Trigger>
                <Select.Content>
                  {#each Object.entries(deviceCategoryLabels()) as [value, label] (value)}
                    <Select.Item {value} {label} />
                  {/each}
                </Select.Content>
              </Select.Root>
            </div>

            <div class="space-y-2">
              <Label for="manufacturer">Manufacturer</Label>
              <Input
                name={deviceList.createForm.fields.manufacturer.as("text").name}
                id="manufacturer"
                bind:value={inlineManufacturer}
                placeholder="For example, Dexcom, Insulet"
              />
            </div>

            {#if showInlineAid}
              <div class="space-y-2">
                <Label for="aid-algorithm">AID algorithm</Label>
                <Select.Root
                  type="single"
                  name={deviceList.createForm.fields.aidAlgorithm.as("select").name}
                  bind:value={inlineAidAlgorithm}
                >
                  <Select.Trigger id="aid-algorithm">
                    {inlineAidAlgorithm
                      ? (labelFor(aidAlgorithmLabels(), inlineAidAlgorithm) ?? inlineAidAlgorithm)
                      : "Select algorithm"}
                  </Select.Trigger>
                  <Select.Content>
                    {#each Object.entries(aidAlgorithmLabels()) as [value, label] (value)}
                      <Select.Item {value} {label} />
                    {/each}
                  </Select.Content>
                </Select.Root>
              </div>
            {/if}
          </div>
          <input {...deviceList.createForm.fields.isCurrent.as("hidden", true)} />
          {#each deviceList.createForm.fields.allIssues() ?? [] as issue, i (i)}
            <p class="text-sm text-destructive">{issue.message}</p>
          {/each}
        </Card.Content>
        <Card.Footer class="flex justify-end gap-2">
          <Button
            type="button"
            variant="outline"
            onclick={resetInlineForm}
            disabled={!!deviceList.createForm.pending}
          >
            Cancel
          </Button>
          <Button type="submit" disabled={!canAddInline || !!deviceList.createForm.pending}>
            {deviceList.createForm.pending ? "Adding..." : "Add device"}
          </Button>
        </Card.Footer>
      </form>
    </Card.Root>
  {:else}
    <Button
      variant="outline"
      onclick={() => {
        inlineSubmission.clear();
        showInlineForm = true;
      }}
    >
      <Plus class="h-4 w-4 mr-1" />
      Add device
    </Button>
  {/if}
{:else}
  <!-- ── Dialog variant (settings-style) ───────────────────────── -->

  {#if canWrite && nextPrimaries.length > 0}
    <Alert.Root variant="info" class="mb-3">
      <Star />
      <Alert.Title>Your primary CGM is not in use: {primary?.name ?? "Unknown device"}</Alert.Title>
      <Alert.Description>
        <p>Which CGM is the new primary?</p>
        <div class="flex flex-wrap gap-2 pt-2">
          {#each nextPrimaries as device (device.id)}
            <Button
              size="sm"
              variant="outline"
              disabled={isNaming}
              onclick={() => askToName(device)}
            >
              {deviceName(device)}
            </Button>
          {/each}
          <Button size="sm" variant="ghost" disabled={isNaming} onclick={() => namePrimary(null)}>
            No primary CGM
          </Button>
        </div>
      </Alert.Description>
    </Alert.Root>
  {/if}

  {#if deviceList.failed}
    <ReadFailed compact message="Could not load the devices. Reload the page to try again." />
  {:else if deviceList.pending}
    <ReadPending />
  {:else if deviceList.items.length === 0}
    <EmptyState
      art="cgm-sensor"
      variant="outline"
      title="No devices added yet"
      body={canWrite ? "Add your first device to get started." : undefined}
    />
  {:else}
    <div class="space-y-3">
      {#each deviceList.items as device, i (device.id)}
        <div class="flex flex-wrap items-center gap-x-2 gap-y-1 rounded-lg border p-3">
          <div class="min-w-0 grow basis-48 space-y-1">
            <div class="flex items-center gap-2 flex-wrap">
              <span class="font-medium text-sm">
                {device.manufacturer ?? "Unknown"}
                {device.model ?? ""}
              </span>
              <Badge variant="secondary">
                {labelFor(deviceCategoryLabels(), device.deviceCategory) ?? device.deviceCategory}
              </Badge>
              {#if device.isCurrent}
                <Badge variant="success">Current</Badge>
              {/if}
              {#if device.id && device.id === deviceList.primaryId}
                <Badge>Primary CGM</Badge>
                {#if primary?.state === PrimaryCgmState.NotSending}
                  <Badge variant="warning">Not sending</Badge>
                {/if}
              {/if}
            </div>
            <div class="flex items-center gap-3 text-xs text-muted-foreground flex-wrap">
              {#if device.aidAlgorithm && device.aidAlgorithm !== AidAlgorithm.None}
                <span>AID: {aidAlgorithmLabels()[device.aidAlgorithm] ?? device.aidAlgorithm}</span>
              {/if}
              {#if device.startDate}
                <span>From {formatDate(device.startDate)}</span>
              {/if}
              {#if device.endDate}
                <span>Until {formatDate(device.endDate)}</span>
              {/if}
              {#if device.serialNumber}
                <span class="font-mono">SN: {device.serialNumber}</span>
              {/if}
              {#if device.deviceCategory === DeviceCategory.CGM}
                <a class="underline" href={sensorChangeSettingsHref}>Sensor change detection</a>
              {/if}
            </div>
            {#if device.id && device.id === deviceList.primaryId}
              <p class="text-xs text-muted-foreground">
                {#if primary?.state === PrimaryCgmState.NotSending}
                  It sent no usable reading in the last 12 minutes. Until it sends one, alerts and
                  the current glucose use the newest reading of any CGM.
                {:else}
                  Alerts and the current glucose use this CGM.
                {/if}
              </p>
              {#if canWrite}
                <Button
                  variant="link"
                  size="inline-xs"
                  disabled={isNaming}
                  onclick={() => namePrimary(null)}
                >
                  Remove as primary
                </Button>
              {/if}
            {:else if canWrite && canBePrimary(device)}
              <Button
                variant="link"
                size="inline-xs"
                disabled={isNaming}
                onclick={() => askToName(device)}
              >
                Make primary
              </Button>
            {/if}
          </div>
          {#if canWrite}
            <div class="ml-auto flex items-center gap-1">
              {#if deviceList.items.length > 1}
                <div class="flex flex-col">
                  <Button
                    variant="ghost"
                    size="icon-xs"
                    aria-label="Move device up in priority"
                    disabled={!canMove(i, -1)}
                    onclick={() => moveDevice(i, -1)}
                  >
                    <ChevronUp class="h-4 w-4" />
                  </Button>
                  <Button
                    variant="ghost"
                    size="icon-xs"
                    aria-label="Move device down in priority"
                    disabled={!canMove(i, 1)}
                    onclick={() => moveDevice(i, 1)}
                  >
                    <ChevronDown class="h-4 w-4" />
                  </Button>
                </div>
              {/if}
              <Button
                variant="ghost"
                size="icon"
                aria-label="Edit device"
                onclick={() => openDialog(device)}
              >
                <Pencil class="h-4 w-4" />
              </Button>
              <Button
                variant="ghost"
                size="icon"
                aria-label="Delete {deviceName(device)}"
                onclick={() => askToDelete(device)}
              >
                <Trash2 class="h-4 w-4 text-destructive" />
              </Button>
            </div>
          {/if}
        </div>
      {/each}
    </div>
  {/if}

  <!-- Add button for dialog variant -->
  {#if canWrite}
    <div class="pt-2">
      <Button size="sm" onclick={() => openDialog()}>
        <Plus class="mr-2 h-4 w-4" />
        Add device
      </Button>
    </div>
  {/if}

  <!-- Discovered sources: unattributed streams seen recently -->
  {#if deviceList.discoveredSources.length > 0}
    <div class="pt-4 space-y-2">
      <div>
        <h4 class="text-sm font-medium">Discovered sources</h4>
        <p class="text-xs text-muted-foreground">
          Streams seen in recent readings that are not linked to a device yet.
          {#if canWrite}
            Register one to attribute its readings.
          {/if}
        </p>
      </div>
      <div class="space-y-2">
        {#each
          deviceList.discoveredSources as source (JSON.stringify([
            source.dataSource,
            source.device,
          ]))
        }
          <div class="flex items-center justify-between rounded-lg border border-dashed p-3">
            <div class="space-y-1 min-w-0 flex-1">
              <div class="flex items-center gap-2 flex-wrap">
                <span class="font-medium text-sm">
                  {source.device || source.dataSource || "Unknown source"}
                </span>
                {#if source.device && source.dataSource}
                  <Badge variant="outline" class="font-mono">{source.dataSource}</Badge>
                {/if}
              </div>
              <div class="flex items-center gap-3 text-xs text-muted-foreground flex-wrap">
                <span>
                  {plural(source.readingCount ?? 0, ["# reading", "# readings"])}
                </span>
                <span>Last seen {formatLastSeen(source.lastSeen)}</span>
              </div>
            </div>
            {#if canWrite}
              <Button
                variant="outline"
                size="sm"
                class="ml-2 shrink-0"
                onclick={() => registerDiscovered(source)}
              >
                Register as device
              </Button>
            {/if}
          </div>
        {/each}
      </div>
    </div>
  {/if}

  <!-- Device Dialog -->
  <Dialog.Root bind:open={dialogOpen}>
    <Dialog.Content class="sm:max-w-lg">
      <Dialog.Header>
        <Dialog.Title>
          {editing ? "Edit device" : "Add device"}
        </Dialog.Title>
        <Dialog.Description>
          {editing
            ? "Update the details of this device."
            : "Add a new device to your patient record."}
        </Dialog.Description>
      </Dialog.Header>

      <form
        {...activeForm.enhance(async ({ submit }) => {
          await dialogSubmission.run(submit, () => {
            if (activeForm.result) dialogOpen = false;
          });
        })}
      >
        <FormError issues={dialogSubmission.error} />
        {#if editing?.id}
          <input {...deviceList.updateForm.fields.id.as("hidden", editing.id)} />
        {/if}
        <div class="@container space-y-4 py-4">
          <div class="space-y-2">
            <Label for="device-name">Device</Label>
            <DeviceNameCombobox
              id="device-name"
              catalog={deviceList.catalog}
              value={deviceModel}
              catalogId={deviceCatalogId}
              onPick={pickDialog}
              onCustom={nameDialog}
            />
            <input {...deviceFields.model.as("hidden", deviceModel)} />
            {#if deviceCatalogId}
              <input {...deviceFields.catalogId.as("hidden", deviceCatalogId)} />
            {/if}
            {#if trackerNote(dialogEntry)}
              <p class="text-xs text-muted-foreground">{trackerNote(dialogEntry)}</p>
            {/if}
          </div>

          <div class="space-y-2">
            <Label for="device-category">Category</Label>
            <Select.Root
              type="single"
              name={deviceFields.deviceCategory.as("select").name}
              bind:value={deviceCategory}
              onValueChange={(v: string) => {
                if (dialogEntry && dialogEntry.category !== v) deviceCatalogId = "";
              }}
            >
              <Select.Trigger id="device-category">
                {labelFor(deviceCategoryLabels(), deviceCategory) ?? deviceCategory}
              </Select.Trigger>
              <Select.Content>
                {#each Object.entries(deviceCategoryLabels()) as [value, label] (value)}
                  <Select.Item {value} {label} />
                {/each}
              </Select.Content>
            </Select.Root>
          </div>

          <div class="space-y-2">
            <Label for="device-manufacturer">Manufacturer</Label>
            <Input
              name={deviceFields.manufacturer.as("text").name}
              id="device-manufacturer"
              bind:value={deviceManufacturer}
              placeholder="For example, Medtronic, Dexcom"
            />
          </div>

          {#if showAidAlgorithm}
            <div class="space-y-2">
              <Label for="device-aid">AID algorithm</Label>
              <Select.Root
                type="single"
                name={deviceFields.aidAlgorithm.as("select").name}
                bind:value={deviceAidAlgorithm}
              >
                <Select.Trigger id="device-aid">
                  {deviceAidAlgorithm
                    ? (labelFor(aidAlgorithmLabels(), deviceAidAlgorithm) ?? deviceAidAlgorithm)
                    : "Select algorithm"}
                </Select.Trigger>
                <Select.Content>
                  {#each Object.entries(aidAlgorithmLabels()) as [value, label] (value)}
                    <Select.Item {value} {label} />
                  {/each}
                </Select.Content>
              </Select.Root>
            </div>
          {/if}

          <div class="space-y-2">
            <Label for="device-serial">Serial number</Label>
            <Input
              name={deviceFields.serialNumber.as("text").name}
              id="device-serial"
              bind:value={deviceSerialNumber}
              placeholder="Optional"
            />
          </div>

          <UsageDateFields
            idPrefix="device"
            startName={deviceFields.startDate.as("date").name}
            endName={deviceFields.endDate.as("date").name}
            bind:startDate={deviceStartDate}
            bind:endDate={deviceEndDate}
          />

          <div class="flex items-center gap-2">
            <Checkbox
              id="device-current"
              name={deviceFields.isCurrent.as("checkbox").name}
              bind:checked={deviceIsCurrent}
            />
            <Label for="device-current">Currently in use</Label>
          </div>

          <div class="space-y-2">
            <Label for="device-notes">Notes</Label>
            <Textarea
              name={deviceFields.notes.as("text").name}
              id="device-notes"
              bind:value={deviceNotes}
              placeholder="Any additional notes about this device"
              rows={2}
            />
          </div>

          {#each activeForm.fields.allIssues() ?? [] as issue, i (i)}
            <p class="text-sm text-destructive">{issue.message}</p>
          {/each}
        </div>

        <Dialog.Footer>
          <Button type="button" variant="outline" onclick={() => (dialogOpen = false)}>
            Cancel
          </Button>
          <Button
            type="submit"
            disabled={dialogSaving || endsBeforeStart(deviceStartDate, deviceEndDate)}
          >
            {#if dialogSaving}
              <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            {:else}
              <Save class="mr-2 h-4 w-4" />
            {/if}
            {editing ? "Update" : "Add"} Device
          </Button>
        </Dialog.Footer>
      </form>
    </Dialog.Content>
  </Dialog.Root>
{/if}

<ConfirmDialog
  open={toName !== null}
  onOpenChange={(open) => {
    if (!open) toName = null;
  }}
  title="Make this the primary CGM"
  confirmLabel="Make primary"
  busy={isNaming}
  onConfirm={() => namePrimary(toName?.id ?? null)}
>
  {#snippet description()}
    Alerts and the current glucose use <strong>{toName ? deviceName(toName) : ""}</strong> while it
    sends usable readings, also when another CGM has a newer one. If it sends none for 12 minutes,
    they use the newest reading of any CGM.
  {/snippet}

  <p class="text-sm text-muted-foreground">
    The primary CGM moves to the top of the list, so charts and reports use it first. Averages of
    past days with two CGMs can change a little.
  </p>
  {#if namingError}
    <p role="alert" class="text-sm text-destructive">{namingError}</p>
  {/if}
</ConfirmDialog>

<ConfirmDialog
  open={toDelete !== null}
  onOpenChange={(open) => {
    if (!open) toDelete = null;
  }}
  title="Delete device"
  confirmLabel="Delete"
  destructive
  busy={isDeleting}
  onConfirm={handleDelete}
>
  {#snippet description()}
    Nocturne deletes <strong>{toDelete ? deviceName(toDelete) : ""}</strong> from your device list.
    You cannot undo this action.
  {/snippet}

  {#if deleteError}
    <p role="alert" class="text-sm text-destructive">{deleteError}</p>
  {/if}
</ConfirmDialog>
