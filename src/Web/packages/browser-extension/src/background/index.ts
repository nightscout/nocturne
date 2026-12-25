import { nocturne } from "../lib/api";
import { NotLinkedError, onLinkChanged, readLink, sameConnection, type Link } from "../lib/session";
import {
  displayFrom,
  onSettingsChanged,
  readDisplay,
  readSettings,
  writeDisplay,
} from "../lib/settings";
import { readServerClock, serverTime } from "@nocturne/app/stores/server-clock.svelte";
import { singleFlightWithRerun } from "@nocturne/app/utils/single-flight";
import { REFRESH_MESSAGE } from "../lib/messages";
import { NOTIFICATION_FEATURES } from "../lib/target";
import * as notifier from "./notifier";
import { ensureRealtime, stopRealtime, type RealtimeHandlers } from "./realtime";
import { showNoReading, showReading } from "./toolbar";

/**
 * The background: Chrome's service worker, Firefox's event page. It holds the realtime connection
 * to the linked site, raises its in-app notifications as browser notifications and draws the
 * current reading on the toolbar. Alert rules run on the server only; this follows what they
 * deliver to the person's account.
 *
 * Both browsers stop an idle background. The hub's pings keep it running while connected, and a
 * one-minute alarm starts it again to reconnect and catch up on what it missed.
 */

const TICK_ALARM = "tick";
const DISPLAY_REFRESH_MS = 15 * 60_000;
const DATA_SETTLE_MS = 2_000;

let displayReadAt = 0;
let ticking: Promise<void> | null = null;
let dataTimer: ReturnType<typeof setTimeout> | undefined;

function report(error: unknown): void {
  if (error instanceof NotLinkedError) return;
  console.warn("Nocturne:", error);
}

function run(task: () => Promise<void>): void {
  task().catch(report);
}

const handlers: RealtimeHandlers = {
  // A push carries no actions; the list serves this credential's, and the toast's buttons come from it.
  notificationCreated: () => run(reconcileNotifications),
  notificationUpdated: (notification) => {
    const id = notification.id;
    if (id && notification.readAt) run(() => notifier.withdraw(id));
  },
  notificationArchived: (notification) => {
    const id = notification.id;
    if (id) run(() => notifier.forget(id));
  },
  dataChanged: () => {
    clearTimeout(dataTimer);
    dataTimer = setTimeout(() => run(refreshReading), DATA_SETTLE_MS);
  },
  reconnected: () => run(reconcileNotifications),
};

async function refreshReading(): Promise<void> {
  const api = await nocturne();
  if (Date.now() - displayReadAt > DISPLAY_REFRESH_MS) {
    const preferences = await api.preferences.getPreferences();
    await writeDisplay(displayFrom(preferences.preferences));
    displayReadAt = Date.now();
  }
  const asked = Date.now();
  const summary = await api.summary.getSummary(0, false);
  if (summary.serverMills) readServerClock(summary.serverMills, asked);
  await showReading(summary, await readDisplay(), await readSettings(), serverTime(Date.now()));
}

async function readAndReconcile(): Promise<void> {
  const link = await readLink();
  if (!link || link.needsRelink) return;
  const api = await nocturne();
  await notifier.reconcile(await api.notifications.getNotifications(), link);
}

/** Pushes and reconnects that arrive while a read is in flight share one more read. */
const reconcileNotifications = singleFlightWithRerun(readAndReconcile);

async function disconnect(link: Link | null): Promise<void> {
  await stopRealtime();
  await notifier.clearAll();
  await showNoReading(
    link?.needsRelink ? "Nocturne: connect the site again" : "Nocturne: not connected"
  );
}

async function tick(): Promise<void> {
  if (!(await chrome.alarms.get(TICK_ALARM)))
    await chrome.alarms.create(TICK_ALARM, { periodInMinutes: 1 });

  const link = await readLink();
  if (!link || link.needsRelink) {
    await disconnect(link);
    return;
  }
  // A failed connection must not keep the reading and the list from catching up.
  await ensureRealtime(link.server, handlers).catch(report);
  await Promise.all([refreshReading().catch(report), reconcileNotifications().catch(report)]);
}

/** One pass at a time, so overlapping wake-ups never open two connections. */
function tickOnce(): Promise<void> {
  ticking ??= tick().finally(() => (ticking = null));
  return ticking;
}

chrome.runtime.onInstalled.addListener((details) => {
  if (details.reason === chrome.runtime.OnInstalledReason.INSTALL)
    void chrome.runtime.openOptionsPage();
  run(tickOnce);
});
chrome.runtime.onStartup.addListener(() => run(tickOnce));
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === TICK_ALARM) run(tickOnce);
});
chrome.runtime.onMessage.addListener((message: unknown) => {
  if (message === REFRESH_MESSAGE) run(tickOnce);
});
if (NOTIFICATION_FEATURES.buttons) {
  chrome.notifications.onButtonClicked.addListener((toast, index) =>
    run(() => notifier.pressButton(toast, index))
  );
}
chrome.notifications.onClicked.addListener((toast) => run(() => notifier.open(toast)));

onLinkChanged((link, previous) => {
  // A refresh rewrites the link with new tokens; only a new link or an unlink resets the state.
  if (sameConnection(link, previous) && !link?.needsRelink) return;
  displayReadAt = 0;
  run(async () => {
    await disconnect(link);
    if (link && !link.needsRelink) await tickOnce();
  });
});
onSettingsChanged(() =>
  run(async () => {
    if (await readLink()) await refreshReading();
  })
);

run(tickOnce);
