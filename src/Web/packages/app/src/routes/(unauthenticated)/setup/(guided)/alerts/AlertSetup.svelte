<script lang="ts">
  import { onDestroy, onMount, untrack } from "svelte";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import BellRing from "@lucide/svelte/icons/bell-ring";
  import Check from "@lucide/svelte/icons/check";
  import Info from "@lucide/svelte/icons/info";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { FormError } from "#lib/forms/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import {
    confirmSetupTestAlertReceived,
    getAlertSetup,
    getSetupTestAlert,
    keepSetupChannel,
    saveAlertSetup,
    sendSetupTestAlert,
    setUrgentLowRecipient,
  } from "#lib/api/generated/setupAlerts.generated.remote.js";
  import { getSetupHub } from "#lib/api/generated/setupHubs.generated.remote.js";
  import {
    AlertRouting,
    AlertThresholdSource,
    ChannelType,
    StarterAlertKind,
    type AlertSetupStatus,
    type AlertSetupTest,
    type StarterAlertRule,
  } from "#lib/api/index.js";
  import ChannelsSection from "#lib/components/alerts/ChannelsSection.svelte";
  import ChannelsNotSent from "#lib/components/alerts/ChannelsNotSent.svelte";
  import { findChannelMeta } from "#lib/components/alerts/channelMeta.js";
  import { channelRepairText, isNotSending } from "#lib/components/alerts/channelState.svelte.js";
  import { channelLabel as channelKindLabel } from "#lib/components/alerts/channelText.svelte.js";
  import {
    channelStateOf,
    hasUnreadState,
    toChannelDef,
    toChannelRequest,
    type ChannelDef,
  } from "#lib/components/alerts/types.js";
  import {
    getNotificationPermission,
    requestNotificationPermission,
  } from "#lib/audio/alarm-sounds.js";
  import { listenForAlertNotifications } from "#lib/stores/alert-notifications.svelte.js";
  import { getUnitLabel } from "#lib/utils/formatting.js";
  import { alertsProblemText } from "#lib/setup-hub/alerts-problem.svelte.js";
  import type { PatientVoice } from "#lib/onboarding/patient-voice.svelte.js";
  import { fresh } from "#lib/api/fresh-query.js";
  import { formatList } from "#lib/utils/formatting.js";
  import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
  import PlanBadge from "#lib/setup-plan/PlanBadge.svelte";
  import { plannedProducts, planProductName } from "#lib/setup-plan/plan-meaning.svelte.js";

  let { status: initial, voice }: { status: AlertSetupStatus; voice: PatientVoice } = $props();

  // The form edits its own copy; the server's answer after each save replaces it.
  const loaded = untrack(() => initial);
  let status = $state(loaded);
  let rules = $state(copyRules(loaded));
  let elsewhere = $state(!loaded.toThisDevice);
  let channels = $state<ChannelDef[]>((loaded.channels ?? []).map(toChannelDef));
  /** The owner asked for the channels shown here on every alert, though they did not edit them. */
  let sameForEvery = $state(false);

  let test = $state<AlertSetupTest | null>(null);
  let answer = $state<"asking" | "no" | "yes" | null>(null);
  let acknowledged = $state(false);
  /** The deliveries the owner says arrived, asked only of a test that went to more than one channel. */
  let ticked = $state<string[]>([]);
  let busy = $state(false);
  let saving = $state(false);
  let error = $state<string | undefined>(undefined);
  let permission = $state(getNotificationPermission());

  // A test alert reaches this page the way a real alert reaches the app: as an alert on the
  // owner's account that the page raises as a system notification.
  onMount(() => listenForAlertNotifications(() => page.data.effectivePermissions));

  let destroyed = false;
  onDestroy(() => (destroyed = true));

  const plannedPlaces = $derived(plannedProducts(guidePlan.accepted, "alert").map(planProductName));

  const caregiver = $derived(status.routing === AlertRouting.ToYouAsCaregiver);
  const unitLabel = $derived(getUnitLabel(status.glucoseUnits === "mmol" ? "mmol" : "mg/dl"));
  const urgentLowOff = $derived(
    rules.find((r) => r.kind === StarterAlertKind.UrgentLow)?.isEnabled === false
  );
  const anyOn = $derived(rules.some((r) => r.isEnabled));
  const sent = $derived((test?.deliveries ?? []).filter((d) => d.status !== "failed"));
  /** An API older than this page names no deliveries, so there is nothing to select. */
  const asksWhere = $derived(
    (test?.deliveries ?? []).length > 1 && (test?.deliveries ?? []).every((d) => d.id)
  );
  const arrived = $derived(asksWhere ? sent.filter((d) => ticked.includes(d.id!)) : sent);
  const arrivedWhileClosed = $derived(
    arrived.some((d) => d.deliversWhileClosed ?? status.deliversWhileClosed)
  );
  const needsClosedChannel = $derived(
    status.needsDeliveryWhileClosed &&
      !(arrived.length > 0
        ? arrivedWhileClosed
        : status.deliversWhileClosed || sent.some((d) => d.deliversWhileClosed))
  );
  /** What to do about each saved channel that does not send, so that the next test reaches it. */
  const channelsToRepair = $derived((status.channels ?? []).map(toChannelDef).filter(isNotSending));
  /**
   * Whether the test arrived nowhere and a channel that works while Nocturne is closed does not
   * send: it then needs its repair, not another place.
   */
  const closedChannelToRepair = $derived(
    arrived.length === 0 && channelsToRepair.some((c) => c.channelType !== ChannelType.InApp)
  );
  const needsAcknowledgement = $derived(
    !status.needsDeliveryWhileClosed && arrived.length > 0 && !arrivedWhileClosed
  );

  function copyRules(from: AlertSetupStatus) {
    return (from.rules ?? []).map((r) => ({
      kind: r.kind!,
      isEnabled: r.isEnabled ?? true,
      threshold: r.threshold ?? undefined,
      setInRuleEditor: r.setInRuleEditor ?? false,
    }));
  }

  function label(kind: StarterAlertKind): string {
    switch (kind) {
      case StarterAlertKind.UrgentLow:
        return "Urgent low";
      case StarterAlertKind.Low:
        return "Low";
      case StarterAlertKind.High:
        return "High";
      case StarterAlertKind.NoReadings:
        return "No readings for 20 minutes";
    }
  }

  function direction(kind: StarterAlertKind): string | null {
    if (kind === StarterAlertKind.High) return "Above";
    if (kind === StarterAlertKind.NoReadings) return null;
    return "Below";
  }

  function channelLabel(type: ChannelType | undefined): string {
    if (type === ChannelType.InApp) return "This device";
    const meta = findChannelMeta(type);
    return meta ? channelKindLabel(meta.type) : String(type);
  }

  function channelName(channel: ChannelDef): string {
    const place =
      channel.destinationLabel ||
      (channel.channelType === ChannelType.InApp ? undefined : channel.destination);
    const kind = channelLabel(channel.channelType);
    return place ? `${kind} (${place})` : kind;
  }

  async function run(action: () => Promise<void>, fallback: string) {
    busy = true;
    error = undefined;
    try {
      await action();
    } catch (err) {
      error = describeSubmitError(err, fallback);
    } finally {
      busy = false;
    }
  }

  const chosenChannels = () => (elsewhere ? channels.map(toChannelRequest) : undefined);

  let uneditedChannels = $state(JSON.stringify(chosenChannels()));
  const channelsEdited = $derived(JSON.stringify(chosenChannels()) !== uneditedChannels);
  const keepsChannels = $derived(status.saved === true && !sameForEvery && !channelsEdited);
  const withOwnChannels = $derived(
    (status.rules ?? []).filter((r) => r.hasOwnChannels && !r.onlyToMembers)
  );
  const withoutChannel = $derived(
    (status.rules ?? []).filter((r) => r.hasNoChannel && r.isEnabled)
  );
  const canShare = $derived(!elsewhere || channels.length > 0);
  const onlyToMembers = $derived(
    (status.rules ?? []).filter((r) => r.onlyToMembers && r.isEnabled && r.ruleId)
  );

  function edits() {
    return {
      rules: rules.map((r) => ({
        kind: r.kind,
        isEnabled: r.isEnabled,
        threshold: r.threshold ?? undefined,
      })),
      channels: chosenChannels(),
      keepChannels: keepsChannels,
    };
  }

  let unedited = JSON.stringify(edits());

  /** The channels a test goes to, as far as the page knows them. */
  const places = (of: AlertSetupStatus) =>
    JSON.stringify([
      of.toThisDevice,
      (of.channels ?? []).map((c) => [c.channelType, c.destination, c.state]),
    ]);

  async function save() {
    const testedPlaces = places(status);
    saving = true;
    try {
      status = await saveAlertSetup(edits());
    } finally {
      saving = false;
    }
    rules = copyRules(status);
    // A save gives every channel a new id, which keeping a channel needs, and one to this device
    // stores none.
    channels = (status.channels ?? []).map(toChannelDef);
    // The rule page can leave a rule an in-app channel to the owner alone, which reads as this device.
    elsewhere = !status.toThisDevice;
    sameForEvery = false;
    uneditedChannels = JSON.stringify(chosenChannels());
    unedited = JSON.stringify(edits());
    // A test sent before went to the channels as they were, so its arrival is not asked about.
    if (places(status) !== testedPlaces) answer = null;
  }

  async function keepChannel(channelId: string) {
    busy = true;
    try {
      status = await keepSetupChannel(channelId);
      answer = null;
      return status.channels;
    } finally {
      busy = false;
    }
  }

  const saveOnly = () => run(save, "We could not save your alerts.");

  const sendTest = () =>
    run(async () => {
      if (!elsewhere && permission === "default")
        permission = await requestNotificationPermission();
      const unread = elsewhere && hasUnreadState(channels);
      if (!status.saved || unread || JSON.stringify(edits()) !== unedited) await save();
      test = await sendSetupTestAlert();
      ticked = [];
      answer = "asking";
      await readChannelStates();
      void followTest(test.instanceId!);
    }, "We could not send a test alert.");

  /** Takes the state of each channel as it was when the test was sent, and leaves the edits alone. */
  async function readChannelStates() {
    // The send refreshed the query, so this is the new answer.
    const read = await Promise.resolve(getAlertSetup()).catch(() => null);
    if (!read) return;
    status = read;
    for (const row of channels) {
      const stored = read.channels?.find((c) => c.id !== undefined && c.id === row.id);
      if (stored) Object.assign(row, channelStateOf(stored));
    }
  }

  /**
   * Follows the test's deliveries until none is still sending, while the page stays usable. A read
   * that fails is tried again: the test itself was sent.
   */
  async function followTest(instanceId: string) {
    for (let i = 0; i < 20; i++) {
      const current = await fresh(getSetupTestAlert(instanceId)).catch(() => null);
      if (destroyed || test?.instanceId !== instanceId) return;
      if (current) {
        test = current;
        if (!current.deliveries?.some((d) => d.status === "pending")) return;
      }
      await new Promise((r) => setTimeout(r, 1500));
      if (destroyed || test?.instanceId !== instanceId) return;
    }
  }

  const confirmArrived = () =>
    run(async () => {
      status = await confirmSetupTestAlertReceived({
        instanceId: test!.instanceId!,
        request: {
          acknowledgedOpenPageOnly: acknowledged,
          arrived: arrived.every((d) => d.id) ? arrived.map((d) => d.id!) : undefined,
        },
      });
      answer = "yes";
      await getSetupHub().refresh();
    }, "We could not record that.");

  const allowNotifications = async () => {
    permission = await requestNotificationPermission();
  };

  const toggleMember = (subjectId: string, alerted: boolean) =>
    run(async () => {
      status = await setUrgentLowRecipient({ subjectId, request: { alerted } });
    }, "We could not change that.");
</script>

{#snippet alertLink(rule: StarterAlertRule)}
  <a
    class="text-primary underline underline-offset-4"
    href={resolve("/(authenticated)/alerts/[id]", { id: rule.ruleId! })}
  >
    {label(rule.kind!)}
  </a>
{/snippet}

{#if status.routing === AlertRouting.LeftForRecipient}
  <Alert.Root data-testid="alerts-left-for-recipient">
    <Info />
    <Alert.Description>
      The person you hand this over to will choose where alerts go
    </Alert.Description>
  </Alert.Root>
{:else}
  <div class="flex flex-col gap-8">
    {#if caregiver}
      <p class="text-sm text-muted-foreground" data-testid="alerts-caregiver-note">
        {#if voice.kind === "named" && status.deliversWhileClosed}
          Alerts about {voice.name}'s glucose come to you, including overnight.
        {:else if voice.kind === "named"}
          Alerts about {voice.name}'s glucose come to you.
        {:else if status.deliversWhileClosed}
          Alerts come to you, including overnight.
        {:else}
          Alerts come to you.
        {/if}
      </p>
    {/if}

    <!-- The answer to a save replaces both sections, so nothing is entered in them meanwhile. -->
    <section class="flex flex-col gap-3" inert={saving}>
      <h2 class="text-base font-medium">When to alert</h2>
      <p class="text-sm text-muted-foreground" data-testid="alerts-starting-points">
        {#if status.thresholdsFrom === AlertThresholdSource.Nightscout && voice.kind === "named"}
          These are the thresholds from {voice.name}'s Nightscout site. Check that they are still
          right.
        {:else if status.thresholdsFrom === AlertThresholdSource.Nightscout && caregiver}
          These are the thresholds from the Nightscout site. Check that they are still right.
        {:else if status.thresholdsFrom === AlertThresholdSource.Nightscout}
          These are the thresholds from your Nightscout site. Check that they are still right.
        {:else if voice.kind === "named"}
          These are common starting points. Set them to what you and {voice.name}'s care team
          agreed.
        {:else if caregiver}
          These are common starting points. Set them to what you and the care team agreed.
        {:else}
          These are common starting points. Set them to what you and your care team agreed.
        {/if}
      </p>
      <ul class="flex flex-col divide-y rounded-lg border">
        {#each rules as rule (rule.kind)}
          {@const dir = direction(rule.kind)}
          <li
            class="flex flex-wrap items-center gap-3 px-4 py-3"
            data-testid="starter-rule-{rule.kind}"
          >
            <Switch
              id="rule-{rule.kind}"
              bind:checked={rule.isEnabled}
              aria-label={label(rule.kind)}
            />
            <Label for="rule-{rule.kind}" class="min-w-32 flex-1">{label(rule.kind)}</Label>
            {#if dir && rule.setInRuleEditor}
              <span
                class="text-sm text-muted-foreground"
                data-testid="starter-rule-{rule.kind}-from-editor"
              >
                Set in the rule editor
              </span>
            {:else if dir}
              <span class="flex items-center gap-2 text-sm text-muted-foreground">
                {dir}
                <Input
                  type="number"
                  size="sm"
                  class="w-20"
                  step={status.glucoseUnits === "mmol" ? 0.1 : 1}
                  aria-label="{label(rule.kind)} threshold"
                  disabled={!rule.isEnabled}
                  bind:value={rule.threshold}
                />
                {unitLabel}
              </span>
            {/if}
          </li>
        {/each}
      </ul>
      {#if urgentLowOff}
        <p class="flex items-center gap-2 text-sm text-warning" data-testid="urgent-low-off-note">
          <TriangleAlert class="h-4 w-4" />
          You will not be alerted to urgent lows
        </p>
      {/if}
    </section>

    <section class="flex flex-col gap-3" inert={saving} data-testid="alerts-where">
      <h2 class="text-base font-medium">Where alerts go</h2>
      {#if caregiver}
        <p class="text-sm text-muted-foreground" data-testid="alerts-caregiver-channel">
          Alerts need to reach you while Nocturne is closed, so send them to an app such as
          Telegram, WhatsApp or email.
        </p>
      {/if}
      {#if plannedPlaces.length > 0}
        <!-- Said, not selected: a selected channel changes where alerts go when the form is saved. -->
        <p class="text-sm" data-testid="alerts-planned">
          <PlanBadge /> {formatList(plannedPlaces)}. The plan adds no place.
          {#if !elsewhere}
            Select "Send somewhere else" to see where this server can send alerts.
          {/if}
        </p>
      {/if}
      {#if withOwnChannels.length > 0}
        <Alert.Root
          variant={keepsChannels ? "default" : "warning"}
          data-testid="alerts-own-channels"
        >
          <Info />
          <Alert.Description>
            <p>
              {#if keepsChannels}
                These alerts have their own channels, which are not shown here:
              {:else}
                When you save, these alerts lose their own channels and use the channels shown here:
              {/if}
            </p>
            <ul class="flex flex-wrap gap-x-4">
              {#each withOwnChannels as rule (rule.kind)}
                <li>{@render alertLink(rule)}</li>
              {/each}
            </ul>
          </Alert.Description>
        </Alert.Root>
      {/if}
      {#each withoutChannel as rule (rule.kind)}
        <Alert.Root variant="warning" data-testid="alerts-no-channel-{rule.kind}">
          <TriangleAlert />
          <Alert.Description>
            <p>
              {#if keepsChannels}
                This alert has no channel, so it alerts nobody:
              {:else}
                This alert has no channel. When you save, it gets the channels shown here:
              {/if}
            </p>
            {@render alertLink(rule)}
          </Alert.Description>
        </Alert.Root>
      {/each}
      {#if sameForEvery && !channelsEdited}
        <Button
          variant="link-underlined"
          size="inline"
          class="self-start"
          onclick={() => (sameForEvery = false)}
        >
          Do not change the channels of the other alerts
        </Button>
      {:else if keepsChannels && canShare && withOwnChannels.length + withoutChannel.length > 0}
        <Button
          variant="link-underlined"
          size="inline"
          class="self-start"
          onclick={() => (sameForEvery = true)}
        >
          Use these channels for every alert
        </Button>
      {/if}
      {#each onlyToMembers as rule (rule.kind)}
        <Alert.Root variant="warning" data-testid="alerts-only-to-members-{rule.kind}">
          <TriangleAlert />
          <Alert.Description>
            <p>
              {label(rule.kind!)} goes only to other members in Nocturne, and a test alert does not
              go to them. To finish the setup, add a channel that sends to you.
            </p>
            {@render alertLink(rule)}
          </Alert.Description>
        </Alert.Root>
      {/each}
      {#if elsewhere}
        <ChannelsSection
          bind:channels
          kinds={status.channelTypesOffered ?? []}
          requirement={status.relayRequirement}
          onKeep={keepChannel}
          {busy}
        />
        <Button
          variant="link-underlined"
          size="inline"
          class="self-start"
          onclick={() => (elsewhere = false)}
        >
          Send to this device instead
        </Button>
      {:else}
        <div class="flex items-start gap-3 rounded-lg border px-4 py-3" data-testid="this-device">
          <BellRing class="mt-0.5 h-4 w-4 text-primary" />
          <div class="flex flex-col gap-0.5">
            <span class="text-sm font-medium">This device</span>
            <span class="text-sm text-muted-foreground">Notifications in this browser.</span>
          </div>
        </div>
        <Alert.Root variant="warning" data-testid="this-device-limit">
          <TriangleAlert />
          <Alert.Description>
            Nocturne cannot wake you with this. Browser notifications only show while a signed-in
            Nocturne page is open and the device is awake. To be alerted overnight or when Nocturne
            is closed, send alerts somewhere else.
          </Alert.Description>
        </Alert.Root>
        <Button
          variant="link-underlined"
          size="inline"
          class="self-start"
          onclick={() => (elsewhere = true)}
        >
          Send somewhere else
        </Button>
      {/if}
    </section>

    <section class="flex flex-col gap-3" data-testid="alerts-test">
      {#if status.verified && (answer === "yes" || answer === null)}
        <p class="flex items-center gap-2 text-sm text-success" data-testid="alerts-verified">
          <Check class="h-4 w-4" />
          The test alert arrived. Alerts are set up.
        </p>
      {:else if answer === "yes"}
        <p class="text-sm text-muted-foreground" data-testid="alerts-partly-verified">
          The test alert arrived, but the setup is not complete.
          {#if status.problem}
            {alertsProblemText(status.problem)}
          {/if}
        </p>
      {:else if answer === "asking" && test}
        {#if asksWhere}
          <fieldset class="flex flex-col gap-2" data-testid="alerts-where-arrived">
            <legend class="mb-2 text-base font-medium">Where did it arrive?</legend>
            <p class="mb-2 text-sm text-muted-foreground">
              Select each channel where you received the test alert.
            </p>
            {#each test.deliveries ?? [] as delivery (delivery.id)}
              <div class="flex items-start gap-2">
                <Checkbox
                  id="arrived-{delivery.id}"
                  disabled={delivery.status === "failed"}
                  checked={ticked.includes(delivery.id!)}
                  onCheckedChange={(on) =>
                    (ticked = on
                      ? [...ticked, delivery.id!]
                      : ticked.filter((id) => id !== delivery.id))
                  }
                />
                <Label for="arrived-{delivery.id}" variant="option">
                  {channelLabel(delivery.channelType)}
                  {#if delivery.destination && delivery.channelType !== ChannelType.InApp}
                    <span class="break-all text-muted-foreground">{delivery.destination}</span>
                  {/if}
                  {#if delivery.status === "failed"}
                    <span class="text-warning">Nocturne could not send it.</span>
                  {/if}
                </Label>
              </div>
            {/each}
          </fieldset>
        {:else}
          <p class="text-base font-medium">Did it arrive?</p>
          {#if sent.length === 0}
            <p class="text-sm text-warning" data-testid="alerts-test-failed">
              Nocturne could not send it.
            </p>
          {/if}
        {/if}
        {#if channelsToRepair.length > 0}
          <ChannelsNotSent
            heading="These channels do not send alerts now. When they can send again, send another test."
            messages={channelsToRepair.map((c) => `${channelName(c)}: ${channelRepairText(c)}`)}
          />
        {/if}
        {#if needsClosedChannel && !closedChannelToRepair}
          <p class="text-sm text-muted-foreground" data-testid="alerts-needs-closed-channel">
            To finish, send alerts somewhere that works while Nocturne is closed, then send another
            test.
          </p>
        {:else if needsAcknowledgement}
          <div class="flex items-start gap-2">
            <Checkbox id="acknowledge-open-page" bind:checked={acknowledged} />
            <Label for="acknowledge-open-page" variant="option">
              I understand these alerts only show while Nocturne is open and the device is awake.
            </Label>
          </div>
        {/if}
        <div class="flex gap-2">
          <Button
            disabled={
              busy ||
              arrived.length === 0 ||
              needsClosedChannel ||
              (needsAcknowledgement && !acknowledged)
            }
            onclick={confirmArrived}
          >
            {asksWhere ? "Confirm" : "Yes"}
          </Button>
          <Button variant="outline" disabled={busy} onclick={() => (answer = "no")}>
            {asksWhere ? "It did not arrive" : "No"}
          </Button>
        </div>
      {:else if answer === "no" && test}
        <div
          class="flex flex-col gap-3 rounded-lg border px-4 py-3"
          data-testid="alerts-troubleshooting"
        >
          <p class="text-sm font-medium">Things to check</p>
          <ul class="flex list-disc flex-col gap-2 pl-5 text-sm text-muted-foreground">
            {#if !elsewhere}
              <li data-testid="troubleshoot-permission">
                {#if permission === "granted"}
                  Notifications are allowed in this browser.
                {:else if permission === "denied"}
                  Notifications are blocked for this site. Allow them in your browser's site
                  settings.
                {:else if permission === "unsupported"}
                  This browser cannot show notifications. Try another browser, or send alerts
                  somewhere else.
                {:else}
                  Notifications are not allowed in this browser yet.
                  <Button variant="link" size="inline" onclick={allowNotifications}>
                    Allow notifications
                  </Button>
                {/if}
              </li>
            {/if}
            <li>Check that Do Not Disturb or Focus is off on the device you expected it on.</li>
            {#each test.deliveries ?? [] as delivery, i (i)}
              <li data-testid="troubleshoot-delivery">
                {channelLabel(delivery.channelType)}:
                {#if delivery.status === "delivered"}
                  Nocturne sent it.
                {:else if delivery.status === "failed"}
                  Nocturne could not send it.
                {:else}
                  still sending.
                {/if}
              </li>
            {/each}
          </ul>
        </div>
      {/if}

      <div class="flex flex-wrap items-center gap-3">
        {#if answer !== "asking" || channelsToRepair.length > 0 || sent.length === 0}
          <Button disabled={busy || !anyOn} onclick={sendTest}>
            {test ? "Send another test" : "Send a test alert"}
          </Button>
        {/if}
        {#if status.saved}
          <Button variant="outline" disabled={busy} onclick={saveOnly}>Save changes</Button>
        {/if}
        <FormError issues={error} />
      </div>
      {#if !anyOn}
        <p class="text-sm text-muted-foreground">Switch on at least one alert to send a test.</p>
      {/if}
    </section>

    {#if status.routing === AlertRouting.ToYou && status.saved}
      <section class="flex flex-col gap-3" data-testid="alerts-someone-else">
        <h2 class="text-base font-medium">Alert someone else to urgent lows</h2>
        {#if (status.members ?? []).length > 0}
          <ul class="flex flex-col divide-y rounded-lg border">
            {#each status.members ?? [] as member (member.subjectId)}
              <li class="flex items-center gap-3 px-4 py-3">
                <Switch
                  id="member-{member.subjectId}"
                  checked={member.alertedToUrgentLows ?? false}
                  disabled={busy}
                  onCheckedChange={(on) => toggleMember(member.subjectId!, on)}
                />
                <Label for="member-{member.subjectId}">{member.name}</Label>
              </li>
            {/each}
          </ul>
          <p class="text-sm text-muted-foreground" data-testid="alerts-member-limit">
            They will see your urgent low alerts, including your glucose value, in Nocturne on their
            own account. Like this device, those only show while they have Nocturne open. Ask them
            to set up their own way to be alerted, such as Telegram or WhatsApp, in
            <a
              class="text-primary underline underline-offset-4"
              href={resolve("/(authenticated)/alerts")}
            >
              Alerts
            </a>.
          </p>
        {:else}
          <p class="text-sm text-muted-foreground">
            Invite them from Sharing. Once they join, they appear here to add.
          </p>
          <Button
            variant="outline"
            class="self-start"
            href={resolve("/(unauthenticated)/setup/(guided)/[item]", { item: "sharing" })}
          >
            Go to Sharing
            <ArrowRight class="h-4 w-4" />
          </Button>
        {/if}
      </section>
    {/if}

    <div class="flex flex-wrap gap-x-6 gap-y-2 text-sm">
      <a
        class="text-primary underline underline-offset-4"
        href={resolve("/(authenticated)/alerts/dnd")}
      >
        Set quiet hours
      </a>
      <a
        class="text-primary underline underline-offset-4"
        href={resolve("/(authenticated)/alerts")}
      >
        Open the full rule builder
      </a>
    </div>
  </div>
{/if}
