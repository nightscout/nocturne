<script lang="ts">
  import { page } from "$app/state";
  import {
    AlwaysInBellReason,
    ExternalSenderKind,
    type ExternalNoticeSenderSetting,
    type InAppNotificationType,
  } from "@nocturne/api-client";
  import {
    getBellSettings,
    getExternalSenders,
    setBellSetting,
    setExternalSender,
  } from "#lib/api/generated/notifications.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import SettingsPageSkeleton from "#lib/components/settings/SettingsPageSkeleton.svelte";
  import Bell from "@lucide/svelte/icons/bell";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import { toast } from "svelte-sonner";
  import { categoryHeadings, notificationTypeCopy } from "./notification-types.svelte.js";

  const realtimeStore = tryGetRealtimeStore();
  const settingsQuery = getBellSettings();
  const settings = $derived(settingsQuery.current);
  const copy = $derived(notificationTypeCopy());
  const groups = $derived(
    categoryHeadings()
      .map(([category, heading]) => ({
        category,
        heading,
        rows: (settings ?? []).filter((s) => s.category === category),
      }))
      .filter((group) => group.rows.length > 0)
  );
  const isDemo = $derived(page.data.refusedAsDemoSubject === true);
  const handedOff = $derived(page.data.isHandedOffSession === true);
  const canChange = $derived(!isDemo && !handedOff);
  // The server names the senders only to the person's own sign-in on this server, so a member from
  // another server gets a 403, which shows no section.
  const sendersQuery = $derived(canChange ? getExternalSenders() : null);
  const senders = $derived(sendersQuery?.current ?? []);

  function alwaysOnReason(reason: AlwaysInBellReason): string {
    return reason === AlwaysInBellReason.AlertRuleChannel
      ? "The in-app channel of each alert rule controls if its alerts come to you."
      : "This notice is about the safety of the person monitored.";
  }

  async function save(type: InAppNotificationType, shownInBell: boolean) {
    try {
      await setBellSetting({ type, shownInBell }).updates(
        settingsQuery.withOverride((current) =>
          (current ?? []).map((s) => (s.type === type ? { ...s, shownInBell } : s))
        )
      );
      realtimeStore?.setShownInBell(type, shownInBell);
    } catch (err) {
      if (confirmIdentity.askAfterRefusal(err)) return;
      toast.error(describeSubmitError(err, "Could not save the setting. Try again."));
    }
  }

  const senderKey = (sender: ExternalNoticeSenderSetting) => `${sender.kind}-${sender.senderId}`;

  async function saveSender(sender: ExternalNoticeSenderSetting, muted: boolean) {
    if (!sendersQuery) return;
    try {
      await setExternalSender({ kind: sender.kind, senderId: sender.senderId, muted }).updates(
        sendersQuery.withOverride((current) =>
          (current ?? []).map((s) => (senderKey(s) === senderKey(sender) ? { ...s, muted } : s))
        )
      );
    } catch (err) {
      if (confirmIdentity.askAfterRefusal(err)) return;
      toast.error(describeSubmitError(err, "Could not save the setting. Try again."));
    }
  }
</script>

<svelte:head>
  <title>Notifications - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl space-y-6 p-3 @md:p-6">
  <div class="flex items-center gap-3">
    <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <Bell class="h-6 w-6 text-primary" aria-hidden="true" />
    </div>
    <div>
      <h1 class="text-2xl font-bold tracking-tight">Notifications</h1>
      <p class="text-muted-foreground">
        Select the notifications that show in your bell on this site. The notifications page shows
        all the notifications that you get.
      </p>
    </div>
  </div>

  {#if isDemo}
    <p class="text-sm text-muted-foreground">You cannot change these settings in the demo.</p>
  {:else if handedOff}
    <SignInGate reason="Sign in again to change your notification settings." />
  {/if}

  {#if settingsQuery.error}
    <Alert.Root variant="destructive">
      <AlertTriangle class="h-4 w-4" />
      <Alert.Title>Could not load your notification settings</Alert.Title>
      <Alert.Description>
        {remoteErrorMessage(settingsQuery.error, "Reload the page to try again.")}
      </Alert.Description>
    </Alert.Root>
  {:else if !settings}
    <SettingsPageSkeleton cardCount={3} />
  {:else}
    {#each groups as group (group.category)}
      <section class="space-y-2" aria-labelledby="notification-group-{group.category}">
        <h2 id="notification-group-{group.category}" class="text-lg font-semibold">
          {group.heading}
        </h2>
        <Card.Root size="flush">
          <ul class="divide-y">
            {#each group.rows as setting (setting.type)}
              {@const type = copy[setting.type]}
              <li
                class="flex flex-col gap-3 px-4 py-3 @md:flex-row @md:items-center @md:justify-between @md:px-6"
                data-testid="notification-type-{setting.type}"
              >
                <div class="min-w-0 space-y-1">
                  <p id="bell-name-{setting.type}" class="font-medium">
                    {type.name}
                  </p>
                  <p class="text-sm text-muted-foreground">
                    {type.description}
                  </p>
                  {#if type.setUp}
                    <!-- eslint-disable svelte/no-navigation-without-resolve -- type.setUp.href is resolved in notification-types -->
                    <a
                      href={type.setUp.href}
                      class="inline-flex items-center gap-1 text-sm text-primary hover:underline"
                    >
                      Configure in {type.setUp.label}
                      <ChevronRight class="size-3.5" aria-hidden="true" />
                    </a>
                    <!-- eslint-enable svelte/no-navigation-without-resolve -->
                  {/if}
                </div>
                {#if setting.alwaysInBell}
                  <div class="shrink-0 space-y-1 @md:max-w-64 @md:text-right">
                    <p class="text-sm font-medium">Always on</p>
                    <p class="text-xs text-muted-foreground">
                      {alwaysOnReason(setting.alwaysInBell)}
                    </p>
                  </div>
                {:else}
                  <div class="flex shrink-0 items-center gap-2">
                    <Label for="bell-{setting.type}" size="sm">Show in the bell</Label>
                    <Switch
                      id="bell-{setting.type}"
                      checked={setting.shownInBell}
                      disabled={!canChange}
                      aria-describedby="bell-name-{setting.type}"
                      onCheckedChange={(checked: boolean) => save(setting.type, checked)}
                    />
                  </div>
                {/if}
              </li>
            {/each}
          </ul>
        </Card.Root>
      </section>
    {/each}
  {/if}

  {#if sendersQuery?.error && errorStatus(sendersQuery.error) !== 403}
    <Alert.Root variant="destructive">
      <AlertTriangle class="h-4 w-4" />
      <Alert.Title>Could not load the senders of notices</Alert.Title>
      <Alert.Description>
        {remoteErrorMessage(sendersQuery.error, "Reload the page to try again.")}
      </Alert.Description>
    </Alert.Root>
  {:else if senders.length > 0}
    <section class="space-y-2" aria-labelledby="notification-group-senders">
      <h2 id="notification-group-senders" class="text-lg font-semibold">
        Notices from the operator and apps
      </h2>
      <p class="text-sm text-muted-foreground">
        Turn off Get notices to stop the notices of a sender on this site. If you turn it on again,
        you get only new notices. If you turn off Show in the bell, you still get the notices, but
        your bell does not show them.
      </p>
      <Card.Root size="flush">
        <ul class="divide-y">
          {#each senders as sender (senderKey(sender))}
            <li
              class="flex flex-col gap-3 px-4 py-3 @md:flex-row @md:items-center @md:justify-between @md:px-6"
              data-testid="notice-sender-{senderKey(sender)}"
            >
              <div class="min-w-0 space-y-1">
                <p id="sender-name-{senderKey(sender)}" class="font-medium">{sender.name}</p>
                <p class="text-sm text-muted-foreground">
                  {#if sender.kind === ExternalSenderKind.Operator}
                    The operator of this server. Its notices can be reminders about your account.
                  {:else}
                    Connected app
                  {/if}
                </p>
                {#if sender.remindsInSpiteOfAMute}
                  <p class="text-sm text-muted-foreground">
                    If you turn off Get notices, reminders about your account still reach you.
                  </p>
                {/if}
              </div>
              <div class="flex shrink-0 items-center gap-2">
                <Label for="sender-{senderKey(sender)}" size="sm">Get notices</Label>
                <Switch
                  id="sender-{senderKey(sender)}"
                  checked={!sender.muted}
                  disabled={!canChange}
                  aria-describedby="sender-name-{senderKey(sender)}"
                  onCheckedChange={(checked: boolean) => saveSender(sender, !checked)}
                />
              </div>
            </li>
          {/each}
        </ul>
      </Card.Root>
    </section>
  {/if}
</div>
