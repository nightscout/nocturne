<script lang="ts">
  import {
    ChannelType,
    ChannelUnavailableReason,
    type ChannelStatusEntry,
    type RelayFallbackChannelDto,
  } from "@nocturne/api-client";
  import Plus from "@lucide/svelte/icons/plus";
  import X from "@lucide/svelte/icons/x";
  import { toast } from "svelte-sonner";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Card, CardContent, CardHeader, CardTitle } from "#lib/components/ui/card/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import {
    getRelayFallback,
    updateRelayFallback,
  } from "#lib/api/generated/tenantAlertSettings.generated.remote.js";
  import { getInAppRecipients } from "#lib/api/generated/alertRules.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { liveChannelStatuses } from "./channelStatuses.svelte";
  import { findChannelMeta, isChannelKind, type ChannelKind } from "./channelMeta";
  import {
    channelDestinationLabel,
    channelLabel,
    channelUnavailableText,
    destinationError,
  } from "./channelText.svelte";

  import { channelSecretToSave } from "./types";
  import WebhookSecretField from "./WebhookSecretField.svelte";

  /** A fallback channel as the card edits it. */
  type Draft = RelayFallbackChannelDto & { destination: string; removesSecret?: boolean };

  interface Props {
    /** Whether the caller may change the fallback channels. */
    canEdit: boolean;
    /**
     * Whether a rule has a channel that falls back. The card also shows for a channel stored
     * before.
     */
    used: boolean;
  }

  let { canEdit, used }: Props = $props();

  /** The server's limit on fallback channels. */
  const MAX_CHANNELS = 5;

  const fallbackQuery = getRelayFallback();
  const allowed = $derived(
    (fallbackQuery.current?.allowedChannelTypes ?? []).filter(isChannelKind)
  );
  const throughWebApp = $derived(new Set(fallbackQuery.current?.throughWebAppChannelTypes ?? []));
  const recipientsQuery = $derived(canEdit ? getInAppRecipients() : null);
  const recipients = $derived(recipientsQuery?.current ?? []);

  const statusQuery = liveChannelStatuses();

  function statusOf(type: ChannelKind): ChannelStatusEntry | undefined {
    return statusQuery.current?.channels?.find((c) => c.channelType === type);
  }

  function unavailableText(type: ChannelKind): string | null {
    return channelUnavailableText(type, statusOf(type));
  }

  let draft = $state<Draft[] | null>(null);
  let saving = $state(false);
  // The read can fail after an earlier answer, which then stays on the card.
  const loaded = $derived(fallbackQuery.current !== undefined);
  const stored = $derived(
    (fallbackQuery.current?.channels ?? []).map((c) => ({
      ...c,
      destination: c.destination ?? "",
    }))
  );
  const channels: Draft[] = $derived(draft ?? stored);

  /**
   * Whether the server holds a secret for the channel as it is now edited. Asked of the latest
   * answer, as a save can store another address while a row is still edited.
   */
  function hasStoredSecret(channel: Draft): boolean {
    return (
      !channel.removesSecret &&
      stored.some(
        (c) =>
          c.hasSecret &&
          c.channelType === channel.channelType &&
          c.destination === channel.destination
      )
    );
  }

  function memberName(subjectId: string | undefined): string {
    return recipients.find((r) => r.subjectId === subjectId)?.name ?? "Member";
  }

  function edit(): Draft[] {
    draft ??= stored.map(({ channelType, destination }) => ({ channelType, destination }));
    return draft;
  }

  function add(type: ChannelType): void {
    edit().push({ channelType: type, destination: "" });
  }

  function invalid(channel: RelayFallbackChannelDto): boolean {
    if (channel.channelType === ChannelType.InApp) return !channel.destination;
    return (
      !channel.destination ||
      destinationError(findChannelMeta(channel.channelType), channel.destination) !== null
    );
  }

  async function save(): Promise<void> {
    if (!draft) return;
    saving = true;
    const sent = $state.snapshot(draft);
    try {
      await updateRelayFallback({
        channels: sent.map((c) => ({
          channelType: c.channelType,
          destination: c.destination,
          secret: channelSecretToSave({ secret: c.secret, hasSecret: hasStoredSecret(c) }),
        })),
      });
      // What was changed since the save began is not saved yet.
      if (JSON.stringify(draft) === JSON.stringify(sent)) draft = null;
      toast.success("Fallback channels saved");
    } catch (err) {
      toast.error(describeSubmitError(err, "Could not save the fallback channels. Try again."));
    } finally {
      saving = false;
    }
  }
</script>

{#if used || draft !== null || channels.length > 0}
  <Card data-testid="relay-fallback-card">
    <CardHeader>
      <CardTitle>When a chat channel does not send alerts</CardTitle>
    </CardHeader>
    <CardContent class="space-y-3">
      <p class="text-sm text-muted-foreground">
        If a chat channel or email cannot send an alert, the alert goes to these channels at once.
        The owners of this site also get it in the app. If Nocturne Relay stops, these channels get
        a message about it.
      </p>
      {#if !loaded}
        {#if fallbackQuery.error}
          <p class="text-sm text-destructive" role="alert">
            Could not load the fallback channels. Reload the page to try again.
          </p>
        {:else}
          <p class="text-sm text-muted-foreground" role="status">Loading fallback channels…</p>
        {/if}
      {:else if channels.length === 0}
        <p class="text-sm" data-testid="relay-fallback-default">
          No fallback channel is set. The owners of this site get the alert in the app.
        </p>
      {/if}
      {#each channels as channel, i (i)}
        {@const type = channel.channelType}
        <div
          class="flex items-start gap-2 rounded-md border p-3"
          data-testid="relay-fallback-channel"
        >
          <div class="flex-1 space-y-1.5">
            <div class="text-sm font-medium">
              {isChannelKind(type) ? channelLabel(type) : "Channel"}
            </div>
            {#if isChannelKind(type) && unavailableText(type)}
              <p class="text-xs text-status-warning" data-testid="relay-fallback-unavailable">
                {unavailableText(type)}
              </p>
            {/if}
            {#if type && throughWebApp.has(type)}
              <p class="text-xs text-muted-foreground" data-testid="relay-fallback-web-app">
                This channel uses the web app of this server. It can fail together with your other
                chat channels.
              </p>
            {/if}
            {#if canEdit && type === ChannelType.InApp}
              <Label size="sm" for="relay-fallback-member-{i}">Recipient</Label>
              <Select.Root
                type="single"
                value={channel.destination ?? ""}
                onValueChange={(v) => {
                  edit()[i].destination = v;
                }}
              >
                <Select.Trigger id="relay-fallback-member-{i}" size="sm" class="w-56">
                  {channel.destination ? memberName(channel.destination) : "Select a member"}
                </Select.Trigger>
                <Select.Content>
                  {#each recipients as r (r.subjectId)}
                    <Select.Item value={r.subjectId ?? ""} label={r.name ?? ""} />
                  {/each}
                </Select.Content>
              </Select.Root>
            {:else if canEdit && isChannelKind(type)}
              {@const error = destinationError(findChannelMeta(type), channel.destination)}
              <Label size="sm" for="relay-fallback-dest-{i}">
                {channelDestinationLabel(type) ?? "Destination"}
              </Label>
              <Input
                id="relay-fallback-dest-{i}"
                type="text"
                size="sm"
                aria-invalid={error != null}
                value={channel.destination ?? ""}
                oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
                  edit()[i].destination = e.currentTarget.value.trim();
                }}
              />
              {#if error}
                <p class="text-xs text-status-warning">{error}</p>
              {/if}
              {#if type === ChannelType.Webhook}
                <WebhookSecretField
                  id="relay-fallback-secret-{i}"
                  secret={channel.secret}
                  hasSecret={hasStoredSecret(channel)}
                  urlShown
                  onType={(secret) => {
                    edit()[i].secret = secret;
                  }}
                  onRemove={() => {
                    Object.assign(edit()[i], { removesSecret: true, secret: "" });
                  }}
                />
              {/if}
            {/if}
          </div>
          {#if canEdit}
            <Button
              type="button"
              variant="ghost"
              size="icon-xs"
              aria-label="Remove fallback channel"
              onclick={() => edit().splice(i, 1)}
            >
              <X class="h-4 w-4" />
            </Button>
          {/if}
        </div>
      {/each}
      {#if canEdit && loaded}
        <div class="flex flex-wrap items-center gap-2">
          {#if channels.length < MAX_CHANNELS}
            {#each allowed as type (type)}
              <Button type="button" variant="dashed" size="sm" onclick={() => add(type)}>
                <Plus class="mr-1 h-4 w-4" />
                {channelLabel(type)}
                {#if statusOf(type)?.reason === ChannelUnavailableReason.AdapterNotConfigured}
                  <span class="text-xs text-muted-foreground">(unavailable)</span>
                {/if}
              </Button>
            {/each}
          {:else}
            <p class="text-xs text-muted-foreground">You can set at most 5 fallback channels.</p>
          {/if}
          {#if draft}
            <Button
              type="button"
              size="sm"
              class="ml-auto"
              disabled={saving || draft.some(invalid)}
              onclick={save}
            >
              Save
            </Button>
          {/if}
        </div>
      {/if}
    </CardContent>
  </Card>
{/if}
