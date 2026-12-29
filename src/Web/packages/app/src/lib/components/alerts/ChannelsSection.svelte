<script lang="ts">
  import { platformName } from "@nocturne/bot/platform-names";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import Plus from "@lucide/svelte/icons/plus";
  import Bell from "@lucide/svelte/icons/bell";
  import X from "@lucide/svelte/icons/x";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import CalendarClock from "@lucide/svelte/icons/calendar-clock";
  import RadioTower from "@lucide/svelte/icons/radio-tower";
  import { Debounced } from "runed";
  import { getLinkedPlatforms } from "#lib/api/generated/linkedPlatforms.generated.remote.js";
  import { getCapabilityCatalog } from "#lib/api/generated/clientDevices.generated.remote.js";
  import {
    classifyRelayChannelRequirement,
    getInAppRecipients,
    keepChannel,
  } from "#lib/api/generated/alertRules.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { page } from "$app/state";
  import { canChangeAlertRules } from "#lib/authorization/alert-rules.js";
  import {
    ChannelType,
    AlertRuleSeverity,
    AlertChannelState,
    ChannelUnavailableReason,
    RelayChannelRequirement,
  } from "@nocturne/api-client";
  import type {
    AlertRenotify,
    AlertRuleChannelResponse,
    ChannelStatusEntry,
    DeviceCapabilityCatalog,
    InAppRecipientResponse,
  } from "@nocturne/api-client";
  import { EmptyState } from "#lib/components/shared/index.js";
  import DeviceChannelEditor from "./DeviceChannelEditor.svelte";
  import {
    applyChannelDestination,
    channelStateOf,
    conditionBody,
    currentChannelState,
    isDestinationWithheld,
    isStoredChannel,
    keepsStoredSecret,
    savedLevel,
    type ChannelDef,
    type ConditionNode,
  } from "./types";
  import { channelStateLine } from "./channelState.svelte";
  import { liveChannelStatuses } from "./channelStatuses.svelte";
  import { CHANNEL_META, findChannelMeta, type ChannelMetaEntry } from "./channelMeta";
  import {
    channelDescription,
    channelDestinationHelper,
    channelDestinationLabel,
    channelLabel,
    channelUnavailableText,
    destinationError,
  } from "./channelText.svelte";

  interface Props {
    channels: ChannelDef[];
    /** The rule's severity, forwarded to the device editor's hardware warning. */
    severity?: AlertRuleSeverity;
    /** Narrows the kinds that may be added to these; every kind the API offers when omitted. */
    kinds?: ChannelType[];
    /** The stored rule the channels belong to. A stopped channel is kept on it. */
    ruleId?: string;
    /**
     * Keeps a stopped channel, by its id, for channels that more than one stored rule shares, and
     * answers with the channels as they are then. Used in place of `ruleId`. Without either, no
     * channel can be kept.
     */
    onKeep?: (channelId: string) => Promise<AlertRuleChannelResponse[] | undefined>;
    /** Whether the page saves the channels now, so that none can be kept meanwhile. */
    busy?: boolean;
    /**
     * The rule's conditions. With them, the server says whether the rule may use only channels on
     * Nocturne Relay, and the menu shows that before a channel is picked.
     */
    condition?: ConditionNode | null;
    /** The rule's repeat settings, which say at which level each channel starts. */
    renotify?: AlertRenotify | null;
    /**
     * What the rules these channels go to need of channels on Nocturne Relay, when the server gave
     * it already. The server is asked about the condition when this is omitted.
     */
    requirement?: RelayChannelRequirement;
  }

  let {
    channels = $bindable(),
    severity = AlertRuleSeverity.Warning,
    kinds,
    ruleId,
    onKeep,
    busy = false,
    condition = null,
    renotify = null,
    requirement,
  }: Props = $props();

  const canEdit = $derived(canChangeAlertRules(page.data.effectivePermissions));

  const linkedPlatformsQuery = getLinkedPlatforms();
  const linkedPlatforms = $derived(linkedPlatformsQuery.current?.platforms);

  // The API decides which kinds may be added and which of them need a destination
  // typed in; this table only says how to present them.
  const statusQuery = liveChannelStatuses();
  const statuses = $derived<Map<string, ChannelStatusEntry>>(
    new Map(
      (statusQuery.current?.channels ?? []).flatMap((c): [string, ChannelStatusEntry][] =>
        c.channelType ? [[c.channelType, c]] : []
      )
    )
  );
  const statusPending = $derived(statusQuery.current == null && statusQuery.error == null);
  const statusFailed = $derived(statusQuery.current == null && statusQuery.error != null);

  function isRelayed(channelType: ChannelType | undefined): boolean {
    return channelType !== undefined && statuses.get(channelType)?.viaRelay === true;
  }

  const anyRelayed = $derived(
    (statusQuery.current?.channels ?? []).some((c) => c.viaRelay === true)
  );

  // The server decides what a rule needs of its channels on the relay; asked only when a kind goes
  // through it, and once the person stops editing. Until it answers for the condition shown, or
  // when it cannot answer, the strictest requirement holds. It refuses a reader who cannot change
  // the rule, so that reader is told nothing rather than the strictest guess.
  const requirementInput = $derived(
    canEdit && requirement === undefined && anyRelayed && condition
      ? JSON.stringify({ ...conditionBody(condition), severity })
      : null
  );
  const settledRequirementInput = new Debounced(() => requirementInput, 400);
  let answered = $state<{ input: string; requirement: RelayChannelRequirement } | null>(null);
  const relayRequirement = $derived.by(() => {
    if (requirement !== undefined) return requirement;
    if (requirementInput === null) return RelayChannelRequirement.None;
    return answered?.input === requirementInput
      ? answered.requirement
      : RelayChannelRequirement.NonRelayFirst;
  });

  $effect(() => {
    const input = settledRequirementInput.current;
    if (input === null) return;
    void classifyRelayChannelRequirement(JSON.parse(input)).then(
      (answer) => {
        answered = { input, requirement: answer.requirement ?? RelayChannelRequirement.None };
      },
      () => undefined
    );
  });

  const catalogQuery = getCapabilityCatalog();
  const catalog = $derived<DeviceCapabilityCatalog | null>(catalogQuery.current ?? null);

  function isAlertScreen(c: Pick<ChannelDef, "channelType" | "destination">): boolean {
    return (
      c.channelType === ChannelType.DeviceAction &&
      catalog?.alertScreenKinds?.includes(c.destination ?? "") === true
    );
  }

  const onlyOnScreens = $derived(channels.length > 0 && channels.every(isAlertScreen));

  // As on the server, a screen is not a channel that reaches anyone.
  const reachingChannels = $derived(channels.filter((c) => !isAlertScreen(c)));
  const hasNonRelayChannel = $derived(reachingChannels.some((c) => !isRelayed(c.channelType)));
  const allOnRelay = $derived(reachingChannels.length > 0 && !hasNonRelayChannel);

  /**
   * The server refuses a rule that needs a channel off the relay first when every channel at the
   * lowest level uses the relay.
   */
  function firstLevelOnRelay(of: Pick<ChannelDef, "channelType" | "fromLevel">[]): boolean {
    const levels = of.map((c) => savedLevel(c, renotify));
    const lowest = Math.min(...levels);
    return of.every((c, i) => levels[i] > lowest || isRelayed(c.channelType));
  }

  const lacksNonRelayFirst = $derived(
    relayRequirement === RelayChannelRequirement.NonRelayFirst && firstLevelOnRelay(reachingChannels)
  );

  /**
   * A relayed kind waits while the rule, with it added at level 0, would still lack a channel off
   * the relay.
   */
  function needsNonRelayFirst(type: ChannelType): boolean {
    return (
      relayRequirement === RelayChannelRequirement.NonRelayFirst &&
      firstLevelOnRelay([...reachingChannels, { channelType: type }])
    );
  }

  /** Until the API has answered, no platform is called not linked. */
  function isLinked(opt: ChannelMetaEntry): boolean {
    return !opt.platform || !linkedPlatforms || linkedPlatforms.includes(opt.platform);
  }

  function isNotSetUp(type: ChannelType): boolean {
    return statuses.get(type)?.reason === ChannelUnavailableReason.AdapterNotConfigured;
  }

  function unavailableText(opt: ChannelMetaEntry): string | null {
    return channelUnavailableText(opt.type, statuses.get(opt.type));
  }

  /** Why the server does not deliver on this channel, unless the channel's own state says it. */
  function channelWarning(ch: ChannelDef, opt: ChannelMetaEntry | undefined): string | null {
    if (!opt || currentChannelState(ch).state === AlertChannelState.RelayUnavailable) return null;
    return unavailableText(opt);
  }

  function isOffered(opt: ChannelMetaEntry): boolean {
    return statuses.get(opt.type)?.offered === true;
  }

  function needsDestination(channelType: ChannelType | undefined): boolean {
    return channelType !== undefined && statuses.get(channelType)?.requiresDestination === true;
  }

  // Every entry is listed but disabled until the API has answered, so the menu never
  // silently shrinks to nothing while the query is in flight or after it fails.
  const channelOptions = $derived(
    (statusPending || statusFailed ? CHANNEL_META : CHANNEL_META.filter(isOffered)).filter(
      (o) => !kinds || kinds.includes(o.type)
    )
  );

  function addChannel(opt: ChannelMetaEntry): void {
    const isDevice = opt.type === ChannelType.DeviceAction;
    // Seed a device_action channel with the first catalog kind and a pre-checked
    // `notify` capability where the kind exposes it. Other channels start blank.
    const kind = isDevice ? (catalog?.kinds?.[0] ?? "") : "";
    const metadata =
      isDevice && kind
        ? {
            capabilities: (catalog?.capabilities ?? []).some(
              (c) => c.key === "notify" && (c.kinds ?? []).includes(kind)
            )
              ? ["notify"]
              : [],
          }
        : undefined;
    channels.push({
      _uid:
        typeof crypto !== "undefined" && "randomUUID" in crypto
          ? crypto.randomUUID()
          : Math.random().toString(36).slice(2),
      channelType: opt.type,
      destination: kind,
      destinationLabel: "",
      metadata,
    });
  }

  // An in-app channel left without a recipient goes to whoever saves the rule.
  const SAVER = "saver";

  const mySubjectId = $derived(page.data.user?.subjectId);
  const hasInApp = $derived(channels.some((c) => c.channelType === ChannelType.InApp));
  const recipientsQuery = $derived(canEdit && hasInApp ? getInAppRecipients() : null);
  const others = $derived<InAppRecipientResponse[]>(
    (recipientsQuery?.current ?? []).filter((r) => r.subjectId !== mySubjectId)
  );

  /**
   * Whether the API says that the stored recipient cannot receive. It describes no recipient to a
   * reader who cannot change the rule, only the channel's state.
   */
  function cannotReceive(ch: ChannelDef): boolean {
    if (!isStoredChannel(ch)) return false;
    return ch.recipient
      ? ch.recipient.canReceive === false
      : ch.state === AlertChannelState.NoRecipient;
  }

  function canKeep(ch: ChannelDef): boolean {
    return (
      canEdit &&
      (ruleId !== undefined || onKeep !== undefined) &&
      ch.id !== undefined &&
      isStoredChannel(ch) &&
      ch.state === AlertChannelState.Stopped &&
      ch.typedIn === true
    );
  }

  let keeping = $state<string | null>(null);
  let keepFailure = $state<{ id: string; message: string } | null>(null);

  async function keep(ch: ChannelDef): Promise<void> {
    const id = ch.id;
    if (!id) return;
    keeping = id;
    keepFailure = null;
    try {
      const kept = onKeep
        ? await onKeep(id)
        : (await keepChannel({ ruleId: ruleId!, channelId: id })).channels;
      // A shared channel is kept with every other copy of its address, so each row takes its answer.
      for (const row of channels) {
        const stored = kept?.find((c) => c.id !== undefined && c.id === row.id);
        if (stored) Object.assign(row, channelStateOf(stored));
      }
    } catch (err) {
      keepFailure = {
        id,
        message: describeSubmitError(err, "Could not keep this channel. Try again."),
      };
    } finally {
      keeping = null;
    }
  }

  function recipientValue(ch: ChannelDef): string {
    return !ch.destination || ch.destination === mySubjectId ? SAVER : ch.destination;
  }

  function recipientLabel(ch: ChannelDef): string {
    if (cannotReceive(ch)) return ch.destination ? "Unavailable member" : "No recipient";
    if (isDestinationWithheld(ch)) return ch.goesToCaller ? "Me" : "Member";
    if (recipientValue(ch) === SAVER) return "Me";
    return (
      others.find((r) => r.subjectId === ch.destination)?.name ?? ch.recipient?.name ?? "Member"
    );
  }

  function removeChannel(index: number): void {
    channels.splice(index, 1);
  }

  /** Only Discord can be linked from Nocturne; the other platforms start from a command to the bot. */
  function linkInstruction(platform: string): string {
    switch (platform) {
      case "discord":
        return "Link it in your settings, under Chat accounts, to enable delivery.";
      case "whatsapp":
        return "Send /connect to the Nocturne WhatsApp number to enable delivery.";
      default:
        return `Send /connect to the Nocturne bot in ${platformName(platform)} to enable delivery.`;
    }
  }
</script>

<div class="space-y-2">
  {#if channels.length === 0}
    <EmptyState
      art="chat-bubble"
      size="compact"
      title="No channels configured"
      body={canEdit ? "Add at least one to receive this alert." : undefined}
    />
  {/if}

  {#each channels as ch, i (ch._uid ?? i)}
    {@const opt = findChannelMeta(ch.channelType)}
    {@const Glyph = opt?.icon ?? Bell}
    {@const line = channelStateLine(currentChannelState(ch))}
    {@const warning = channelWarning(ch, opt)}
    <div
      class="flex items-start gap-2 rounded-md border bg-background p-3"
      role="group"
      aria-labelledby="channel-name-{i}"
      aria-describedby={
        [warning && `channel-unavailable-${i}`, line && `channel-state-${i}`]
          .filter(Boolean)
          .join(" ") || undefined
      }
    >
      <span
        class="mt-0.5 grid h-8 w-8 shrink-0 place-items-center rounded bg-muted text-muted-foreground overflow-hidden"
      >
        {#if opt?.logo}
          <img src={opt.logo} alt="" class="h-5 w-5 object-contain" />
        {:else}
          <Glyph class="h-4 w-4" />
        {/if}
      </span>
      <div class="flex-1 space-y-2">
        <div class="flex items-center justify-between gap-2">
          <div>
            <div id="channel-name-{i}" class="flex items-center gap-1.5 text-sm font-medium">
              {opt ? channelLabel(opt.type) : ch.channelType}
              {#if isRelayed(ch.channelType)}
                <span
                  class="inline-flex items-center gap-1 rounded bg-muted px-1.5 py-0.5 text-2xs font-normal text-muted-foreground"
                  data-testid="channel-via-relay"
                >
                  <RadioTower class="h-3 w-3" aria-hidden="true" />
                  Via Nocturne Relay
                </span>
              {/if}
            </div>
            {#if opt}
              <div class="text-xs text-muted-foreground">{channelDescription(opt.type)}</div>
            {/if}
            {#if opt?.platform && !isStoredChannel(ch) && !isLinked(opt) && !isNotSetUp(opt.type)}
              <div class="text-xs text-status-warning mt-0.5">
                {platformName(opt.platform)} not linked. Nothing is delivered until it is connected.
              </div>
            {/if}
            {#if warning}
              <div
                id="channel-unavailable-{i}"
                class="text-xs text-status-warning mt-0.5"
                data-testid="channel-unavailable"
              >
                {warning}
              </div>
            {/if}
            {#if line}
              <p
                id="channel-state-{i}"
                class="mt-0.5 flex items-start gap-1.5 text-xs {line.tone === 'warn'
                  ? 'text-status-warning'
                  : 'text-muted-foreground'}"
                data-testid="channel-state"
              >
                {#if line.tone === "warn"}
                  <TriangleAlert class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
                {:else}
                  <CalendarClock class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
                {/if}
                <span>{line.text}</span>
              </p>
            {/if}
            {#if canKeep(ch)}
              <Button
                type="button"
                variant="outline"
                size="xs"
                class="mt-1.5"
                disabled={busy || keeping === ch.id}
                onclick={() => keep(ch)}
              >
                Keep this channel
              </Button>
              {@const failure = keepFailure}
              {#if failure && failure.id === ch.id}
                <p class="mt-1 text-xs text-destructive" role="alert">{failure.message}</p>
              {/if}
            {/if}
          </div>
          <Button
            type="button"
            variant="ghost"
            size="icon-xs"
            aria-label="Remove channel"
            onclick={() => removeChannel(i)}
          >
            <X class="h-4 w-4" />
          </Button>
        </div>
        {#if opt?.isDeviceAction}
          <DeviceChannelEditor bind:channel={channels[i]} {catalog} {severity} index={i} />
        {:else if ch.channelType === ChannelType.InApp}
          {@const unavailable = cannotReceive(ch)}
          <div class="space-y-1.5">
            <Label size="sm" for="channel-recipient-{i}">Recipient</Label>
            <Select.Root
              type="single"
              value={unavailable ? "" : recipientValue(ch)}
              onValueChange={(v) => {
                channels[i].destination = v === SAVER ? "" : v;
              }}
            >
              <Select.Trigger
                id="channel-recipient-{i}"
                size="sm"
                class="w-56"
                data-testid="in-app-recipient-trigger"
              >
                {recipientLabel(ch)}
              </Select.Trigger>
              <Select.Content>
                <Select.Item value={SAVER} label="Me" />
                {#each others as r (r.subjectId)}
                  <Select.Item value={r.subjectId ?? ""} label={r.name ?? ""} />
                {/each}
              </Select.Content>
            </Select.Root>
            {#if unavailable && canEdit}
              <p class="text-xs text-status-warning">Saving the rule sends this channel to you.</p>
            {:else if !unavailable}
              <p class="text-xs text-muted-foreground">
                Shown in this person's Nocturne notification center.
              </p>
            {/if}
          </div>
        {:else}
          {#if opt && needsDestination(ch.channelType) && !isDestinationWithheld(ch)}
            {@const error = destinationError(opt, ch.destination)}
            {@const helper = channelDestinationHelper(opt.type)}
            <div class="space-y-1.5">
              <Label size="sm" for="channel-dest-{i}">{channelDestinationLabel(opt.type)}</Label>
              <Input
                id="channel-dest-{i}"
                type="text"
                size="sm"
                placeholder={opt.destinationPlaceholder}
                aria-invalid={error != null}
                aria-describedby={
                  error != null
                    ? `channel-dest-error-${i}`
                    : helper
                      ? `channel-dest-helper-${i}`
                      : undefined
                }
                value={ch.destination}
                oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
                  applyChannelDestination(channels[i], e.currentTarget.value);
                }}
              />
              {#if error}
                <p id="channel-dest-error-{i}" class="text-xs text-status-warning">
                  {error}
                </p>
              {:else if helper}
                <p id="channel-dest-helper-{i}" class="text-xs text-muted-foreground">
                  {helper}
                </p>
              {/if}
            </div>
          {:else if canEdit && opt && channelDestinationHelper(opt.type) && !isStoredChannel(ch)}
            <p class="text-xs text-muted-foreground">{channelDestinationHelper(opt.type)}</p>
          {/if}
          {#if ch.channelType === ChannelType.Webhook}
            <div class="space-y-1.5">
              <Label size="sm" for="channel-secret-{i}">Signing secret (optional)</Label>
              <div class="flex items-center gap-2">
                <Input
                  id="channel-secret-{i}"
                  type="password"
                  autocomplete="off"
                  size="sm"
                  placeholder={
                    keepsStoredSecret(ch) ? "Saved. Type to replace" : "Shared with your receiver"
                  }
                  aria-describedby="channel-secret-helper-{i}"
                  value={ch.secret ?? ""}
                  oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
                    channels[i].secret = e.currentTarget.value;
                  }}
                />
                {#if keepsStoredSecret(ch)}
                  <Button
                    type="button"
                    variant="ghost"
                    size="xs"
                    class="shrink-0"
                    onclick={() => {
                      channels[i].hasSecret = false;
                      channels[i].secret = "";
                    }}
                  >
                    Remove
                  </Button>
                {/if}
              </div>
              <p id="channel-secret-helper-{i}" class="text-xs text-muted-foreground">
                Set this to have Nocturne sign each request with an
                <code>X-Nocturne-Signature</code> header your receiver can verify. Leave blank if
                your receiver does not check signatures.{#if
                  keepsStoredSecret(ch) && !isDestinationWithheld(ch)
                }
                  Changing the URL above does not carry the saved secret over. Enter it again.
                {/if}
              </p>
            </div>
            <div class="flex items-start gap-3">
              <Switch
                id="channel-follow-ups-{i}"
                class="mt-0.5"
                aria-describedby="channel-follow-ups-helper-{i}"
                checked={ch.sendsFollowUps ?? false}
                onCheckedChange={(on) => {
                  channels[i].sendsFollowUps = on;
                }}
              />
              <div class="space-y-1">
                <Label size="sm" for="channel-follow-ups-{i}">
                  Also send a message when the alert ends or is acknowledged
                </Label>
                <p id="channel-follow-ups-helper-{i}" class="text-xs text-muted-foreground">
                  Keep this off if your receiver treats each message as a new alert.
                </p>
              </div>
            </div>
          {/if}
          <div class="space-y-1.5">
            <Label size="sm" for="channel-label-{i}">Label (optional)</Label>
            <Input
              id="channel-label-{i}"
              type="text"
              size="sm"
              placeholder="Family channel, work phone…"
              value={ch.destinationLabel ?? ""}
              oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
                channels[i].destinationLabel = e.currentTarget.value;
              }}
            />
          </div>
        {/if}
      </div>
    </div>
  {/each}

  {#if lacksNonRelayFirst}
    <p
      class="flex items-start gap-1.5 text-xs text-status-warning"
      data-testid="relay-non-relay-first"
    >
      <TriangleAlert class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
      <span>
        An urgent low alert needs a channel that does not use Nocturne Relay.
        {#if canEdit && hasNonRelayChannel}
          Under Repeat, set a channel that does not use Nocturne Relay to level 0, or add one here.
        {:else if canEdit}
          Add a channel that does not use Nocturne Relay first.
        {/if}
      </span>
    </p>
  {:else if relayRequirement === RelayChannelRequirement.Warn && allOnRelay}
    <p
      class="flex items-start gap-1.5 text-xs text-status-warning"
      data-testid="relay-only-warning"
    >
      <TriangleAlert class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
      <span>
        All channels of this rule use Nocturne Relay. If the relay stops, this alert goes only to
        the fallback channels.
      </span>
    </p>
  {/if}

  {#if onlyOnScreens}
    <p
      class="flex items-start gap-1.5 text-xs text-status-warning"
      data-testid="screens-only-warning"
    >
      <TriangleAlert class="mt-0.5 h-3 w-3 shrink-0" aria-hidden="true" />
      <span>
        This alert goes only to a TV, which can be off or muted. Add a channel that reaches a
        person.
      </span>
    </p>
  {/if}

  <DropdownMenu.Root>
    <DropdownMenu.Trigger>
      {#snippet child({ props }: { props: Record<string, unknown> })}
        <Button {...props} type="button" variant="dashed" size="sm">
          <Plus class="h-4 w-4 mr-2" /> Add channel
        </Button>
      {/snippet}
    </DropdownMenu.Trigger>
    <DropdownMenu.Content
      class="w-80 max-h-[min(24rem,var(--bits-dropdown-menu-content-available-height))]"
      align="start"
    >
      {#each channelOptions as o (o.type)}
        {@const Glyph = o.icon ?? Bell}
        {@const notSetUp = isNotSetUp(o.type)}
        {@const linked = notSetUp || isLinked(o)}
        {@const warning = unavailableText(o)}
        {@const catalogFailed =
          o.isDeviceAction === true && catalog === null && catalogQuery.error != null}
        {@const catalogPending = o.isDeviceAction === true && catalog === null && !catalogFailed}
        {@const pending = statusPending || catalogPending}
        {@const unavailable = statusFailed || catalogFailed}
        {@const waitsForNonRelay = needsNonRelayFirst(o.type)}
        <DropdownMenu.Item
          class="items-start"
          disabled={pending || unavailable || waitsForNonRelay}
          title={
            linked
              ? undefined
              : `${platformName(o.platform!)} not linked. ${linkInstruction(o.platform!)}`
          }
          onSelect={() => addChannel(o)}
        >
          <span
            class="mt-0.5 grid h-7 w-7 shrink-0 place-items-center rounded bg-muted text-muted-foreground overflow-hidden {!linked
              ? 'opacity-50'
              : ''}"
          >
            {#if o.logo}
              <img src={o.logo} alt="" class="h-4 w-4 object-contain" />
            {:else}
              <Glyph class="h-3.5 w-3.5" />
            {/if}
          </span>
          <span class="flex flex-1 flex-col {!linked ? 'opacity-60' : ''}">
            <span class="flex items-center gap-1.5">
              <span class="text-sm font-medium">{channelLabel(o.type)}</span>
              {#if pending}
                <span
                  class="rounded bg-muted px-1.5 py-0.5 text-2xs uppercase tracking-wide text-muted-foreground"
                >
                  Loading
                </span>
              {:else if unavailable || notSetUp}
                <span
                  class="rounded bg-muted px-1.5 py-0.5 text-2xs uppercase tracking-wide text-muted-foreground"
                >
                  Unavailable
                </span>
              {:else if !linked}
                <span
                  class="rounded bg-muted px-1.5 py-0.5 text-2xs uppercase tracking-wide text-muted-foreground"
                >
                  Not linked
                </span>
              {:else if isRelayed(o.type)}
                <span
                  class="rounded bg-muted px-1.5 py-0.5 text-2xs uppercase tracking-wide text-muted-foreground"
                >
                  Via Nocturne Relay
                </span>
              {/if}
            </span>
            <span class="text-xs text-muted-foreground leading-tight">
              {channelDescription(o.type)}
            </span>
            {#if warning}
              <span
                class="text-xs text-status-warning leading-tight"
                data-testid="channel-option-unavailable"
              >
                {warning}
              </span>
            {/if}
            {#if waitsForNonRelay}
              <span class="text-xs text-status-warning leading-tight">
                {#if hasNonRelayChannel}
                  Under Repeat, set a channel that does not use Nocturne Relay to level 0 first.
                {:else}
                  Add a channel that does not use Nocturne Relay first.
                {/if}
              </span>
            {/if}
          </span>
        </DropdownMenu.Item>
      {/each}
    </DropdownMenu.Content>
  </DropdownMenu.Root>
</div>
