<script lang="ts">
  import { untrack } from "svelte";
  import { resolve } from "$app/paths";
  import { labelFor } from "#lib/components/ui/enum-value.js";
  import Activity from "@lucide/svelte/icons/activity";
  import Cpu from "@lucide/svelte/icons/cpu";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Timer from "@lucide/svelte/icons/timer";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Toggle } from "#lib/components/ui/toggle/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import { FormError } from "#lib/forms/index.js";
  import { daysText, hoursText } from "#lib/utils/count-phrases.svelte.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import {
    InsulinActionTimeNote,
    PatientDeviceManager,
    PatientInsulinManager,
    aidAlgorithmLabels,
  } from "#lib/components/patient/index.js";
  import {
    getDeviceSetup,
    confirmSetupDevice,
    addSetupInsulin,
    removeSetupInsulin,
    setTakesNoInsulin,
    addSetupTracker,
    removeSetupTracker,
  } from "#lib/api/generated/setupDevices.generated.remote.js";
  import { getDevices, getInsulins } from "#lib/api/generated/patientRecords.generated.remote.js";
  import { getSetupHub } from "#lib/api/generated/setupHubs.generated.remote.js";
  import { getPatientRelationship } from "#lib/api/generated/tenantSettings.generated.remote.js";
  import {
    AidAlgorithm,
    DeviceCategory,
    DeviceEvidenceSource,
    InsulinGroup,
    TrackerOfferKind,
    TrackerOfferState,
    type DeviceEvidence,
    type DeviceSlot,
    type InsulinChoice,
    type TrackerOffer,
  } from "#lib/api/index.js";
  import { patientVoice } from "#lib/onboarding/patient-voice.svelte.js";
  import { formatList } from "#lib/utils/formatting.js";

  const setupQuery = getDeviceSetup();
  const hubQuery = getSetupHub();
  const devicesQuery = getDevices();
  const insulinsQuery = getInsulins();
  const relationshipQuery = getPatientRelationship();
  const voice = $derived(patientVoice(relationshipQuery.current));
  const setup = $derived(setupQuery.current);

  const trackerSettingsHref = resolve("/(authenticated)/trackers");
  const alertsHref = resolve("/(authenticated)/alerts");

  // The device and insulin managers below write through their own remote functions, which
  // refresh their lists but not this page's guesses or the hub's done state.
  $effect(() => {
    void devicesQuery.current;
    void insulinsQuery.current;
    untrack(() => {
      void setupQuery.refresh();
      void hubQuery.refresh();
    });
  });

  let busy = $state(false);
  let error = $state<string | undefined>(undefined);
  let chosen = $state<Partial<Record<DeviceCategory, string>>>({});
  /** The owner's own pick of AID app; undefined until they touch the control. */
  let algorithmPick = $state<string | undefined>(undefined);

  async function run(write: () => Promise<unknown>) {
    busy = true;
    error = undefined;
    try {
      await write();
      await hubQuery.refresh();
    } catch (err) {
      error = describeSubmitError(err, "We could not save that. Try again.");
    } finally {
      busy = false;
    }
  }

  const openSlots = $derived((setup?.devices ?? []).filter((s) => !s.recorded));
  const anyGuess = $derived(openSlots.some((s) => s.guess));
  const pumpSlot = $derived(openSlots.find((s) => s.category === DeviceCategory.InsulinPump));

  function selectedId(slot: DeviceSlot): string {
    return chosen[slot.category!] ?? slot.guess?.id ?? "";
  }

  function pickModel(slot: DeviceSlot, id: string) {
    chosen[slot.category!] = id;
    if (slot.category === DeviceCategory.InsulinPump) algorithmPick = undefined;
  }

  // The suggested app only stands while the pump is the one it was seen with.
  const algorithmValue = $derived(
    algorithmPick ??
      (pumpSlot?.guess && selectedId(pumpSlot) === pumpSlot.guess.id
        ? (setup?.algorithm?.algorithm ?? "")
        : "")
  );

  const algorithmOptions = Object.values(AidAlgorithm).filter((a) => a !== AidAlgorithm.Unknown);

  function confirm(slot: DeviceSlot) {
    const catalogId = selectedId(slot);
    if (!catalogId) return;
    const isPump = slot.category === DeviceCategory.InsulinPump;
    const aidAlgorithm = isPump ? algorithmOptions.find((a) => a === algorithmValue) : undefined;
    return run(async () => {
      await confirmSetupDevice({ catalogId, aidAlgorithm });
      await devicesQuery.refresh();
    });
  }

  const evidenceLabels: Record<DeviceEvidenceSource, string> = {
    [DeviceEvidenceSource.Connector]: "Connected account",
    [DeviceEvidenceSource.PumpStatus]: "Pump status",
    [DeviceEvidenceSource.AlgorithmStatus]: "App status",
    [DeviceEvidenceSource.Readings]: "Reading label",
  };

  function evidenceText(e: DeviceEvidence): string {
    const detail =
      e.source === DeviceEvidenceSource.AlgorithmStatus
        ? (labelFor(aidAlgorithmLabels(), e.detail) ?? e.detail)
        : e.detail;
    return `${evidenceLabels[e.source!]}: ${detail}`;
  }

  function toggleInsulin(choice: InsulinChoice) {
    const formulationId = choice.formulation!.id!;
    return run(async () => {
      if (choice.addedHere) await removeSetupInsulin(formulationId);
      else await addSetupInsulin({ formulationId });
      await insulinsQuery.refresh();
    });
  }

  function answerNone(takesNoInsulin: boolean) {
    return run(() => setTakesNoInsulin({ takesNoInsulin }));
  }

  const trackerTitles: Record<TrackerOfferKind, string> = {
    [TrackerOfferKind.Sensor]: "Sensor changes",
    [TrackerOfferKind.Pod]: "Pod changes",
    [TrackerOfferKind.InfusionSet]: "Infusion set changes",
    [TrackerOfferKind.Reservoir]: "Reservoir changes",
    [TrackerOfferKind.Base]: "Pump base replacement",
    [TrackerOfferKind.Controller]: "Controller replacement",
  };

  function trackerName(offer: TrackerOffer): string {
    switch (offer.kind) {
      case TrackerOfferKind.Sensor:
        return `${offer.deviceName} sensor`;
      case TrackerOfferKind.Pod:
        return `${offer.deviceName} pod`;
      case TrackerOfferKind.InfusionSet:
        return `${offer.deviceName} infusion set`;
      case TrackerOfferKind.Base:
        return `${offer.deviceName} pump base`;
      case TrackerOfferKind.Controller:
        return `${offer.deviceName} controller`;
      default:
        return `${offer.deviceName} reservoir`;
    }
  }

  function toggleTracker(offer: TrackerOffer, on: boolean) {
    return run(() =>
      on
        ? addSetupTracker({ kind: offer.kind!, name: trackerName(offer) })
        : removeSetupTracker(offer.kind!)
    );
  }
</script>

{#snippet wearTime(offer: TrackerOffer)}
  {@const days = offer.wearDays ?? 0}
  {@const hours = offer.wearHours ?? 0}
  {#if offer.wearTimeIsTypical}
    {offer.deviceName}: no rated wear time. The tracker uses a typical wear time of
    {daysText(days)}.
  {:else if hours === 0}
    {offer.deviceName}: typically worn for {daysText(days)}
  {:else if days === 0}
    {offer.deviceName}: typically worn for {hoursText(hours)}
  {:else}
    {offer.deviceName}: typically worn for {daysText(days)} and
    {hoursText(hours)}
  {/if}
{/snippet}

{#if !setup}
  <p class="text-sm text-muted-foreground">Looking at what is connected...</p>
{:else}
  <div class="flex flex-col gap-8" data-testid="device-setup">
    <section class="flex flex-col gap-4" aria-labelledby="devices-heading">
      <div class="flex flex-col gap-1">
        <h2 id="devices-heading" class="text-lg font-medium">Sensor and pump</h2>
        {#if openSlots.length > 0}
          <p class="text-sm text-muted-foreground">
            {#if anyGuess}
              {#if voice.kind === "self"}
                We looked at what is connected and think you use these. Is that right?
              {:else if voice.kind === "named"}
                We looked at what is connected and think {voice.name} uses these. Is that right?
              {:else}
                We looked at what is connected and think these are in use. Is that right?
              {/if}
            {:else if voice.kind === "self"}
              Pick the sensor and pump you use.
            {:else if voice.kind === "named"}
              Pick the sensor and pump {voice.name} uses.
            {:else}
              Pick the sensor and pump in use.
            {/if}
          </p>
        {/if}
      </div>

      {#each openSlots as slot (slot.category)}
        {@const isPump = slot.category === DeviceCategory.InsulinPump}
        {@const Icon = isPump ? Cpu : Activity}
        <div
          class="flex flex-col gap-3 rounded-lg border p-4"
          data-testid="device-slot-{isPump ? 'pump' : 'cgm'}"
        >
          <div class="flex items-start gap-3">
            <span class="flex h-9 w-9 shrink-0 items-center justify-center rounded-md bg-muted">
              <Icon class="h-4 w-4" />
            </span>
            <div class="flex min-w-0 flex-1 flex-col gap-1">
              <span class="text-xs text-muted-foreground">
                {isPump ? "Insulin pump" : "Sensor (CGM, continuous glucose monitor)"}
              </span>
              {#if slot.guess}
                <span class="font-medium">{slot.guess.name}</span>
                {#if !slot.modelKnown}
                  <span class="text-xs text-muted-foreground" data-testid="brand-only">
                    We could only tell the brand, so check the model.
                  </span>
                {/if}
                <div class="flex flex-wrap items-center gap-1.5">
                  <span class="text-xs text-muted-foreground">Seen in</span>
                  {#each slot.evidence ?? [] as e, i (i)}
                    <Badge variant="outline">{evidenceText(e)}</Badge>
                  {/each}
                </div>
              {:else}
                <span class="text-sm text-muted-foreground">
                  {isPump
                    ? "Nothing connected names a pump. Pick one, or leave this if no pump is used."
                    : "Nothing connected names a sensor yet. Pick one from the list."}
                </span>
              {/if}
            </div>
          </div>

          <div class="flex flex-wrap items-end gap-2">
            <div class="flex min-w-48 flex-1 flex-col gap-1.5">
              <Label for="model-{slot.category}">
                {slot.guess ? "Or pick another model" : "Model"}
              </Label>
              <Select.Root
                type="single"
                value={selectedId(slot)}
                onValueChange={(v) => pickModel(slot, v)}
              >
                <Select.Trigger id="model-{slot.category}">
                  {slot.choices?.find((c) => c.id === selectedId(slot))?.name ?? "Choose a model"}
                </Select.Trigger>
                <Select.Content>
                  {#each slot.choices ?? [] as choice (choice.id)}
                    <Select.Item value={choice.id!} label={choice.name} />
                  {/each}
                </Select.Content>
              </Select.Root>
            </div>

            {#if isPump}
              <div class="flex min-w-48 flex-1 flex-col gap-1.5">
                <Label for="aid-app">Automated insulin delivery (AID) app</Label>
                <Select.Root
                  type="single"
                  value={algorithmValue}
                  onValueChange={(v) => (algorithmPick = v)}
                >
                  <Select.Trigger id="aid-app">
                    {labelFor(aidAlgorithmLabels(), algorithmValue) ?? "Not set"}
                  </Select.Trigger>
                  <Select.Content>
                    {#each algorithmOptions as algorithm (algorithm)}
                      <Select.Item
                        value={algorithm}
                        label={
                          algorithm === AidAlgorithm.None
                            ? "None (manual mode)"
                            : aidAlgorithmLabels()[algorithm]
                        }
                      />
                    {/each}
                  </Select.Content>
                </Select.Root>
              </div>
            {/if}

            <Button disabled={busy || !selectedId(slot)} onclick={() => confirm(slot)}>
              {slot.guess && selectedId(slot) === slot.guess.id ? "Yes, this one" : "Use this one"}
            </Button>
          </div>

          {#if
            isPump &&
            setup.algorithm &&
            algorithmValue === setup.algorithm.algorithm &&
            algorithmPick === undefined
          }
            <div class="flex flex-wrap items-center gap-1.5" data-testid="algorithm-evidence">
              <span class="text-xs text-muted-foreground">AID app seen in</span>
              {#each setup.algorithm.evidence ?? [] as e, i (i)}
                <Badge variant="outline">{evidenceText(e)}</Badge>
              {/each}
            </div>
          {/if}
        </div>
      {/each}

      <div class="flex flex-col gap-3">
        <h3 class="text-sm font-medium">On record</h3>
        <PatientDeviceManager variant="inline" />
      </div>
    </section>

    <section class="flex flex-col gap-4" aria-labelledby="insulin-heading">
      <div class="flex flex-col gap-1">
        <h2 id="insulin-heading" class="flex items-center gap-2 text-lg font-medium">
          <Syringe class="h-4 w-4" />
          Insulin
        </h2>
        <p class="text-sm text-muted-foreground">
          {#if voice.kind === "self"}
            Which insulins do you use? Pick every one that applies.
          {:else if voice.kind === "named"}
            Which insulins does {voice.name} use? Pick every one that applies.
          {:else}
            Which insulins are used? Pick every one that applies.
          {/if}
        </p>
      </div>

      {#each setup.insulinChoices ?? [] as group (group.group)}
        <div class="flex flex-col gap-2" data-testid="insulin-group-{group.group}">
          <h3 class="text-sm font-medium">
            {group.group === InsulinGroup.RapidActing
              ? "Rapid-acting (mealtime and pump insulin)"
              : "Long-acting (background insulin taken once or twice a day)"}
          </h3>
          <div class="flex flex-wrap gap-2">
            {#each group.choices ?? [] as choice (choice.formulation?.id)}
              {@const onRecordBefore = !!choice.recordedId && !choice.addedHere}
              <Toggle
                variant="outline"
                size="sm"
                pressed={!!choice.recordedId}
                disabled={busy || onRecordBefore}
                title={
                  onRecordBefore ? "Already on record. Change it in patient settings." : undefined
                }
                onPressedChange={() => toggleInsulin(choice)}
              >
                {choice.formulation?.name}
              </Toggle>
            {/each}
          </div>
        </div>
      {/each}

      {#if (setup.otherInsulins?.length ?? 0) > 0}
        <p class="text-sm text-muted-foreground" data-testid="other-insulins">
          Also on record: {formatList((setup.otherInsulins ?? []).flatMap((i) => i.name ?? []))}
        </p>
      {/if}

      <div class="flex items-center gap-2">
        <Switch
          id="takes-no-insulin"
          checked={!!setup.takesNoInsulin}
          disabled={busy || (setup.insulins?.length ?? 0) > 0}
          onCheckedChange={(on) => answerNone(on)}
        />
        <Label for="takes-no-insulin">
          {#if voice.kind === "self"}
            You do not take insulin
          {:else if voice.kind === "named"}
            {voice.name} does not take insulin
          {:else}
            No insulin is taken
          {/if}
        </Label>
      </div>

      {#if setup.actionTime}
        <InsulinActionTimeNote actionTime={setup.actionTime} {voice} />
      {/if}

      <Collapsible.Root>
        <Collapsible.Trigger>
          {#snippet child({ props }: { props: Record<string, unknown> })}
            <Button {...props} variant="link" size="sm">Using an insulin not listed here?</Button>
          {/snippet}
        </Collapsible.Trigger>
        <Collapsible.Content class="flex flex-col gap-3 pt-2">
          <PatientInsulinManager variant="inline" />
        </Collapsible.Content>
      </Collapsible.Root>
    </section>

    {#if (setup.trackers?.length ?? 0) > 0}
      <section class="flex flex-col gap-4" aria-labelledby="trackers-heading">
        <div class="flex flex-col gap-1">
          <h2 id="trackers-heading" class="flex items-center gap-2 text-lg font-medium">
            <Timer class="h-4 w-4" />
            Trackers
          </h2>
          <p class="text-sm text-muted-foreground">
            A tracker counts how long a sensor, pod, infusion set, reservoir or pump part is in use.
            It shows when the next change is due. It restarts when a change is logged. These are
            optional, and the wear time can be changed in
            <a class="underline" href={trackerSettingsHref}>tracker settings</a>.
          </p>
          <p class="text-sm text-muted-foreground">
            Trackers do not send alerts on their own yet. Alerts for changes can be set up in
            <a class="underline" href={alertsHref}>Alerts</a>.
          </p>
        </div>
        {#each setup.trackers ?? [] as offer (offer.kind)}
          <div
            class="flex items-center justify-between gap-4 rounded-lg border p-3"
            data-testid="tracker-{offer.kind}"
          >
            <div class="flex flex-col gap-0.5">
              <Label for="tracker-{offer.kind}">{trackerTitles[offer.kind!]}</Label>
              <span class="text-xs text-muted-foreground">{@render wearTime(offer)}</span>
              {#if offer.startsByHand}
                <span class="text-xs text-muted-foreground">
                  Your devices do not report this change. Start the tracker in tracker settings when
                  you replace the part.
                </span>
              {/if}
            </div>
            {#if offer.state === TrackerOfferState.AlreadyTracked}
              <div class="flex items-center gap-2 text-sm">
                <Badge variant="secondary">Already tracked</Badge>
                <a class="underline" href={trackerSettingsHref}>Tracker settings</a>
              </div>
            {:else}
              <Switch
                id="tracker-{offer.kind}"
                checked={offer.state === TrackerOfferState.AddedHere}
                disabled={busy}
                onCheckedChange={(on) => toggleTracker(offer, on)}
              />
            {/if}
          </div>
        {/each}
      </section>
    {/if}

    <FormError issues={error} />

    <p class="text-xs text-muted-foreground">
      This is a record of equipment, not medical advice. Follow the instructions that came with each
      device and the care team's advice.
    </p>
  </div>
{/if}
