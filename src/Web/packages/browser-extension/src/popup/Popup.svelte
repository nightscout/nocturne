<script lang="ts">
  import { onMount } from "svelte";
  import { serverTime } from "@nocturne/app/stores/server-clock.svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Settings from "@lucide/svelte/icons/settings";
  import {
    type ActiveExcursionResponse,
    type InAppNotificationDto,
    type V4SummaryResponse,
  } from "@nocturne/api-client";
  import { nocturne, type Nocturne } from "../lib/api";
  import { serverError } from "../lib/api-errors";
  import { describeError } from "../lib/errors";
  import { askWorkerToRefresh } from "../lib/messages";
  import { NotLinkedError, onLinkChanged, readLink, type Link } from "../lib/session";
  import { displayFrom, readDisplay, writeDisplay, type Display } from "../lib/settings";
  import { readSummary } from "../lib/summary";
  import { applyTheme, storeTileColours } from "../lib/theme";
  import { setServer } from "../lib/sveltekit/app-paths";
  import { page } from "../lib/sveltekit/app-state.svelte";
  import ActiveAlerts from "./ActiveAlerts.svelte";
  import GlucoseReadout from "./GlucoseReadout.svelte";
  import NotificationList from "./NotificationList.svelte";

  /** How often an open popup reads again; the service worker follows the site live. */
  const REFRESH_MS = 30_000;

  let link = $state<Link | null | undefined>(undefined);
  let api = $state<Nocturne | null>(null);
  let display = $state<Display | null>(null);
  let summary = $state<V4SummaryResponse | null>(null);
  let alerts = $state<ActiveExcursionResponse[] | null>(null);
  let notifications = $state<InAppNotificationDto[] | null>(null);
  let error = $state<string | null>(null);
  let loaded = $state(false);
  let readAt = $state(Date.now());
  const now = $derived(serverTime(readAt));

  const host = $derived(link ? new URL(link.server).host : null);

  /** A read the credential's scopes or the person's role do not allow answers with nothing. */
  async function allowed<T>(read: Promise<T>, fallback: T): Promise<T> {
    try {
      return await read;
    } catch (e) {
      if (serverError(e)?.status === 403) return fallback;
      throw e;
    }
  }

  async function load() {
    try {
      const client = api ?? (await nocturne());
      api = client;
      const [permissions, preferences, nextSummary, nextAlerts, nextNotifications] =
        await Promise.all([
          allowed(client.permissions.getMyPermissions(), null),
          allowed(client.preferences.getPreferences(), null),
          allowed(readSummary(client), null),
          allowed(client.alerts.getActiveAlerts(), []),
          client.notifications.getNotifications(),
        ]);
      page.data.effectivePermissions = permissions?.scopes ?? [];
      if (preferences) {
        // The plain value, not the state proxy: Firefox cannot store a proxy.
        const next = displayFrom(preferences.preferences);
        display = next;
        await writeDisplay(next);
        applyTheme(next);
        await storeTileColours();
      }
      summary = nextSummary;
      alerts = nextAlerts;
      notifications = nextNotifications;
      loaded = true;
      error = null;
    } catch (e) {
      if (e instanceof NotLinkedError) link = await readLink();
      else error = describeError(e);
    } finally {
      // Also after a failed read, so that the values it leaves on screen go on aging.
      readAt = Date.now();
    }
  }

  function changed() {
    void load();
    askWorkerToRefresh();
  }

  onMount(() => {
    void (async () => {
      display = await readDisplay();
      link = await readLink();
      if (link && !link.needsRelink) {
        setServer(link.server);
        await load();
      }
    })();
    const timer = setInterval(() => void load(), REFRESH_MS);
    const stopListening = onLinkChanged((next) => {
      if (next?.server !== link?.server || next?.needsRelink !== link?.needsRelink)
        location.reload();
    });
    return () => {
      clearInterval(timer);
      stopListening();
    };
  });
</script>

<div class="flex w-90 flex-col">
  <header class="flex items-center justify-between gap-2 border-b px-3 py-2">
    <div class="min-w-0">
      <h1 class="text-sm font-semibold">Nocturne</h1>
      {#if host}
        <p class="truncate text-xs text-muted-foreground">{host}</p>
      {/if}
    </div>
    <div class="flex items-center gap-1">
      {#if link && !link.needsRelink}
        <Button variant="ghost" size="icon-sm" href="{link.server}/" aria-label="Open Nocturne">
          <ExternalLink class="h-4 w-4" />
        </Button>
      {/if}
      <Button
        variant="ghost"
        size="icon-sm"
        onclick={() => chrome.runtime.openOptionsPage()}
        aria-label="Settings"
      >
        <Settings class="h-4 w-4" />
      </Button>
    </div>
  </header>

  {#if link === undefined}
    <div class="flex justify-center py-8">
      <Loader2 class="h-5 w-5 animate-spin text-muted-foreground" />
    </div>
  {:else if !link || link.needsRelink}
    <div class="flex flex-col items-center gap-3 px-4 py-6 text-center">
      <p class="text-sm">
        {#if link?.needsRelink}
          The site no longer accepts the sign-in of this browser. Connect the site again.
        {:else}
          Connect your Nocturne site to see your glucose, alerts and notifications here.
        {/if}
      </p>
      <Button size="sm" onclick={() => chrome.runtime.openOptionsPage()}>Connect a site</Button>
    </div>
  {:else}
    {#if error}
      <p class="border-b px-3 py-2 text-xs text-destructive" role="alert">{error}</p>
    {/if}
    {#if summary && display}
      <GlucoseReadout {summary} units={display.units} {now} />
    {:else if !loaded && !error}
      <div class="flex justify-center py-8">
        <Loader2 class="h-5 w-5 animate-spin text-muted-foreground" />
      </div>
    {/if}
    {#if api && alerts}
      <ActiveAlerts {alerts} {api} {now} onChange={changed} />
    {/if}
    {#if api && notifications}
      <NotificationList {notifications} {api} onChange={changed} />
    {/if}
  {/if}
</div>
