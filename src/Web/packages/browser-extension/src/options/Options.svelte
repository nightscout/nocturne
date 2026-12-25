<script lang="ts">
  import { onMount } from "svelte";
  import { Alert, AlertDescription } from "@nocturne/ui/ui/alert";
  import { Button } from "@nocturne/ui/ui/button";
  import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@nocturne/ui/ui/card";
  import { Input } from "@nocturne/ui/ui/input";
  import { Label } from "@nocturne/ui/ui/label";
  import { Switch } from "@nocturne/ui/ui/switch";
  import BellRing from "@lucide/svelte/icons/bell-ring";
  import CircleCheck from "@lucide/svelte/icons/circle-check";
  import Link2 from "@lucide/svelte/icons/link-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { describeError } from "../lib/errors";
  import { askWorkerToRefresh } from "../lib/messages";
  import { openServerPage } from "../lib/notification-actions";
  import {
    beginLink,
    onLinkChanged,
    originPattern,
    readLink,
    serverOrigin,
    unlink,
    type DeviceFlow,
    type Link,
  } from "../lib/session";
  import { DEFAULT_SETTINGS, readSettings, writeSettings, type Settings } from "../lib/settings";
  import { BROWSER_NAME, NOTIFICATION_FEATURES } from "../lib/target";

  let link = $state<Link | null>(null);
  let address = $state("");
  let flow = $state<DeviceFlow | null>(null);
  let busy = $state(false);
  let error = $state<string | null>(null);
  let settings = $state<Settings>({ ...DEFAULT_SETTINGS });
  let pending: AbortController | null = null;

  const connected = $derived(!!link && !link.needsRelink);
  const expiryTime = $derived(
    flow
      ? new Date(flow.expiresAt).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" })
      : ""
  );

  async function connect() {
    error = null;
    const origin = serverOrigin(address);
    if (!origin) {
      error = "Type the address of your Nocturne site, for example nocturne.example.com.";
      return;
    }
    // The browser asks the person here, so this must be the first await of the click.
    const granted = await chrome.permissions.request({ origins: [originPattern(origin)] });
    if (!granted) {
      error = `The extension cannot connect to ${origin} without your permission.`;
      return;
    }

    busy = true;
    pending?.abort();
    const controller = new AbortController();
    pending = controller;
    try {
      const started = await beginLink(origin);
      flow = started.flow;
      await openServerPage(started.flow.verificationUriComplete ?? started.flow.verificationUri);
      link = await started.complete(controller.signal);
      askWorkerToRefresh();
    } catch (e) {
      if (!controller.signal.aborted) error = describeError(e);
    } finally {
      if (pending === controller) pending = null;
      flow = null;
      busy = false;
    }
  }

  function cancel() {
    pending?.abort();
  }

  async function disconnect() {
    busy = true;
    error = null;
    const server = link?.server;
    try {
      await unlink();
      if (server) await chrome.permissions.remove({ origins: [originPattern(server)] });
      link = null;
    } catch (e) {
      error = describeError(e);
    } finally {
      busy = false;
    }
  }

  async function change(patch: Partial<Settings>) {
    settings = await writeSettings(patch);
  }

  function testNotification() {
    void chrome.notifications.create(`test:${Date.now()}`, {
      type: chrome.notifications.TemplateType.BASIC,
      iconUrl: chrome.runtime.getURL("icons/icon-128.png"),
      title: "Test notification",
      message: "Alerts and notifications from Nocturne show like this.",
    });
  }

  onMount(() => {
    void readLink().then((stored) => {
      link = stored;
      if (stored) address = stored.server;
    });
    void readSettings().then((stored) => (settings = stored));
    return onLinkChanged((next) => (link = next));
  });
</script>

<main class="mx-auto flex max-w-xl flex-col gap-6 px-4 py-8">
  <h1 class="text-2xl font-semibold">Nocturne for {BROWSER_NAME}</h1>

  <Card>
    <CardHeader>
      <CardTitle class="flex items-center gap-2"><Link2 class="h-4 w-4" /> Site</CardTitle>
      <CardDescription>
        The extension shows the glucose, alerts and notifications of one Nocturne site. Alert rules
        run on the site. The extension shows what they send to your account.
      </CardDescription>
    </CardHeader>
    <CardContent class="space-y-4">
      {#if error}
        <Alert variant="destructive">
          <AlertDescription>{error}</AlertDescription>
        </Alert>
      {/if}

      {#if connected && link}
        <p class="flex items-center gap-2 text-sm">
          <CircleCheck class="h-4 w-4 text-success" />
          Connected to {new URL(link.server).host}
        </p>
        <Button variant="outline" onclick={disconnect} disabled={busy}>Disconnect</Button>
      {:else if flow}
        <div class="space-y-2 text-sm">
          <p>
            A tab of your site is open. Sign in there if necessary, then make sure it shows this
            code and approve:
          </p>
          <p class="font-mono text-2xl tracking-widest">{flow.userCode}</p>
          <p class="text-muted-foreground">
            The code expires at {expiryTime}. Keep this page open until you approve.
          </p>
        </div>
        <div class="flex gap-2">
          <Button
            variant="outline"
            onclick={() => openServerPage(flow!.verificationUriComplete ?? flow!.verificationUri)}
          >
            Open the approval page again
          </Button>
          <Button variant="ghost" onclick={cancel}>Cancel</Button>
        </div>
      {:else}
        {#if link?.needsRelink}
          <p class="text-sm">
            The site no longer accepts the sign-in of this browser. Connect the site again.
          </p>
        {/if}
        <form
          class="space-y-2"
          onsubmit={(event) => {
            event.preventDefault();
            void connect();
          }}
        >
          <Label for="server">Site address</Label>
          <div class="flex gap-2">
            <Input
              id="server"
              bind:value={address}
              placeholder="nocturne.example.com"
              disabled={busy}
            />
            <Button type="submit" disabled={busy || !address.trim()}>
              {#if busy}
                <Loader2 class="h-4 w-4 animate-spin" />
              {/if}
              Connect
            </Button>
          </div>
        </form>
      {/if}
    </CardContent>
  </Card>

  <Card>
    <CardHeader>
      <CardTitle class="flex items-center gap-2">
        <BellRing class="h-4 w-4" /> In this browser
      </CardTitle>
      <CardDescription>
        These settings apply to {BROWSER_NAME} on the devices where you are signed in to
        {BROWSER_NAME}.
      </CardDescription>
    </CardHeader>
    <CardContent class="space-y-4">
      <div class="flex items-center justify-between gap-4">
        <Label for="alerts">Show alerts as {BROWSER_NAME} notifications</Label>
        <Switch
          id="alerts"
          checked={settings.alertNotifications}
          onCheckedChange={(checked) => change({ alertNotifications: checked })}
        />
      </div>
      <div class="flex items-center justify-between gap-4">
        <Label for="other">Show other notifications as {BROWSER_NAME} notifications</Label>
        <Switch
          id="other"
          checked={settings.otherNotifications}
          onCheckedChange={(checked) => change({ otherNotifications: checked })}
        />
      </div>
      <div class="flex items-center justify-between gap-4">
        <Label for="toolbar">Show the current glucose on the toolbar icon</Label>
        <Switch
          id="toolbar"
          checked={settings.toolbarGlucose}
          onCheckedChange={(checked) => change({ toolbarGlucose: checked })}
        />
      </div>
      <p class="text-sm text-muted-foreground">
        If no notification shows, make sure that your system lets {BROWSER_NAME} show notifications.
      </p>
      {#if !NOTIFICATION_FEATURES.buttons}
        <p class="text-sm text-muted-foreground">
          {BROWSER_NAME} notifications have no buttons. To acknowledge an alert, select the Nocturne
          icon on the toolbar.
        </p>
      {/if}
      <Button variant="outline" onclick={testNotification}>Show a test notification</Button>
    </CardContent>
  </Card>
</main>
