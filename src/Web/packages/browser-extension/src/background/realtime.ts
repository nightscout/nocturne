import {
  HttpTransportType,
  HubConnectionBuilder,
  HubConnectionState,
  LogLevel,
  type HubConnection,
} from "@microsoft/signalr";
import { HubEvent, type InAppNotificationDto } from "@nocturne/api-client";
import { accessToken } from "../lib/session";

/** What the service worker does with the events of the site's data hub (`/hubs/data`). */
export interface RealtimeHandlers {
  notificationCreated(notification: InAppNotificationDto): void;
  notificationUpdated(notification: InAppNotificationDto): void;
  notificationArchived(notification: InAppNotificationDto): void;
  /** New data of any kind, so the current reading may have changed. */
  dataChanged(): void;
  /** Connected again after a drop, so events may have been missed. */
  reconnected(): void;
}

let connection: HubConnection | null = null;
let connectedServer: string | null = null;

/**
 * `Authorize` joins the tenant's authorized group (`dataUpdate`) and, for a credential that names
 * its subject, that subject's group (`notificationCreated`, `notificationUpdated`,
 * `notificationArchived`). It is called again after every reconnect, on a new connection.
 */
async function authorize(hub: HubConnection): Promise<void> {
  const { token } = await accessToken();
  const result = await hub.invoke<{ success?: boolean }>("Authorize", { token });
  if (!result?.success) throw new Error("The site refused the realtime connection.");
}

/**
 * Connects to the linked site's data hub, or keeps the connection there is. A connection that gave
 * up reconnecting is replaced, so the service worker's minute alarm brings it back.
 */
export async function ensureRealtime(server: string, handlers: RealtimeHandlers): Promise<void> {
  if (
    connection &&
    connectedServer === server &&
    connection.state !== HubConnectionState.Disconnected
  ) {
    return;
  }
  await stopRealtime();

  const hub = new HubConnectionBuilder()
    .withUrl(`${server}/hubs/data`, {
      accessTokenFactory: async () => (await accessToken()).token,
      // A service worker has no cookies to send and needs none: the token authenticates.
      withCredentials: false,
      transport: HttpTransportType.WebSockets,
    })
    .withAutomaticReconnect([0, 2_000, 10_000, 30_000])
    .configureLogging(LogLevel.Warning)
    .build();

  hub.on(HubEvent.NotificationCreated, (notification: InAppNotificationDto) =>
    handlers.notificationCreated(notification)
  );
  hub.on(HubEvent.NotificationUpdated, (notification: InAppNotificationDto) =>
    handlers.notificationUpdated(notification)
  );
  hub.on(HubEvent.NotificationArchived, (payload: { notification?: InAppNotificationDto }) => {
    if (payload?.notification) handlers.notificationArchived(payload.notification);
  });
  hub.on(HubEvent.DataUpdate, () => handlers.dataChanged());
  // The server copies the subject's non-alert notifications to its devices; the extension
  // already follows every one of them through the events above.
  hub.on(HubEvent.DeviceNotification, () => {});
  // A hub that is not authorized joins no groups and gets no events, so it is stopped. The next
  // ensureRealtime, at the latest the minute alarm, replaces a stopped hub.
  hub.onreconnected(() => {
    void authorize(hub).then(
      () => handlers.reconnected(),
      () => hub.stop()
    );
  });

  connection = hub;
  connectedServer = server;
  try {
    await hub.start();
    await authorize(hub);
  } catch (error) {
    if (connection === hub) await stopRealtime();
    throw error;
  }
}

export async function stopRealtime(): Promise<void> {
  const hub = connection;
  connection = null;
  connectedServer = null;
  if (hub) await hub.stop();
}
