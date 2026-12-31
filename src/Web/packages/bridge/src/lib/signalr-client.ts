import { HubConnection, HubConnectionBuilder, LogLevel } from "@microsoft/signalr";
import { createHash } from "crypto";
import logger from "./logger.js";
import MessageTranslator from "./message-translator.js";
import { AlarmLevel, HubEvent } from "../constants.js";
import { fieldsOf, isRecord, type Payload } from "./payload.js";
import type { AlarmEvent, OverlayAlarms } from "../types.js";
import type { AlarmAckSubscriber } from "./socketio-server.js";

interface SignalRConfig {
  hubUrl: string;
  alarmHubUrl?: string;
  configHubUrl?: string;
  reconnectAttempts: number;
  reconnectDelay: number;
  maxReconnectDelay: number;
  instanceKey: string;
  /**
   * Extra headers sent on every SignalR HTTP request (negotiate + WebSocket upgrade). Used to pass
   * X-Forwarded-Host for tenant resolution.
   */
  connectionHeaders?: Record<string, string>;
  /**
   * Asked before each reconnect; the client reconnects only on true and asks again on its next
   * attempt otherwise. A tenant's hubs are reached by slug, so a slug that came to name another
   * tenant would otherwise reconnect this client to that tenant's data.
   */
  confirmReconnect?: () => Promise<boolean>;
}

function isSetupRequiredError(error: unknown): boolean {
  return error instanceof Error && error.message.includes('"setupRequired":true');
}

class SignalRClient {
  private messageHandler: MessageTranslator;
  private dataConnection: HubConnection | null = null;
  private alarmConnection: HubConnection | null = null;
  private configConnection: HubConnection | null = null;
  private reconnectAttempts: number = 0;
  private reconnectDelay: number;
  private maxReconnectDelay: number;
  private hubUrl: string;
  private alarmHubUrl?: string;
  private configHubUrl?: string;
  private instanceKey: string;
  private connectionHeaders: Record<string, string>;
  private confirmReconnect?: () => Promise<boolean>;
  private isConnecting: boolean = false;
  private connectPromise: Promise<void> | null = null;
  private reconnectTimer: ReturnType<typeof setTimeout> | null = null;
  private disconnectRequested: boolean = false;
  private isCleaningUpConnections: boolean = false;
  private connectionLossPromise: Promise<void> | null = null;
  private readonly connectionStartPromises = new Map<HubConnection, Promise<void>>();

  constructor(messageHandler: MessageTranslator, config: SignalRConfig) {
    this.messageHandler = messageHandler;
    this.hubUrl = config.hubUrl;
    this.alarmHubUrl = config.alarmHubUrl;
    this.configHubUrl = config.configHubUrl;
    this.reconnectDelay = config.reconnectDelay;
    this.maxReconnectDelay = config.maxReconnectDelay;
    this.instanceKey = config.instanceKey;
    this.connectionHeaders = config.connectionHeaders ?? {};
    this.confirmReconnect = config.confirmReconnect;
  }

  async connect(): Promise<void> {
    if (this.disconnectRequested) return;
    if (this.connectionLossPromise) await this.connectionLossPromise;
    if (this.disconnectRequested || this.isConnected()) return;

    if (this.connectPromise) {
      await this.connectPromise;
      return;
    }

    this.connectPromise = this.connectInternal();
    try {
      await this.connectPromise;
    } finally {
      this.connectPromise = null;
    }
  }

  private async connectInternal(): Promise<void> {
    if (this.isConnecting) {
      logger.warn("SignalR connection attempt already in progress");
      return;
    }

    this.isConnecting = true;

    try {
      this.dataConnection = this.buildConnection(this.hubUrl);
      this.setupDataEventHandlers();

      await this.startConnection(this.dataConnection);
      logger.info("SignalR DataHub connection established");

      await this.authenticateWithDataHub();
      const relayed = await this.subscribeToStorageCollections();

      if (this.alarmHubUrl) {
        this.alarmConnection = this.buildConnection(this.alarmHubUrl);
        this.setupAlarmEventHandlers();

        await this.startConnection(this.alarmConnection);
        logger.info("SignalR AlarmHub connection established");

        await this.subscribeToAlarmHub();
      }

      if (this.configHubUrl) {
        const keyHash = createHash("sha256").update(this.instanceKey).digest("hex");
        this.configConnection = this.buildConnection(this.configHubUrl, {
          // X-Instance-Service marks this as a genuine service call so the
          // API honors the instance key (a bare key is ignored).
          headers: {
            "X-Instance-Key": keyHash,
            "X-Instance-Service": "nocturne-bridge",
          },
        });
        this.setupConfigEventHandlers();

        await this.startConnection(this.configConnection);
        logger.info("SignalR ConfigHub connection established");

        await this.subscribeToConfigHub();
      }

      // Last, since a hub that fails takes the data hub down with it: each retry would otherwise
      // report a relay that comes and goes, and have every client read again.
      if (this.dataConnection?.state === "Connected") this.messageHandler.handleRelayState(relayed);
      this.reconnectAttempts = 0;
    } catch (error) {
      logger.error("Failed to connect to SignalR hub:", error);
      await this.cleanupFailedConnections();
      await this.handleReconnect(isSetupRequiredError(error));
    } finally {
      this.isConnecting = false;
    }
  }

  private buildConnection(
    hubUrl: string,
    options?: { headers?: Record<string, string> }
  ): HubConnection {
    const headers = { ...this.connectionHeaders, ...options?.headers };
    return new HubConnectionBuilder()
      .withUrl(hubUrl, Object.keys(headers).length > 0 ? { headers } : {})
      .configureLogging(LogLevel.Information)
      .build();
  }

  private async startConnection(connection: HubConnection): Promise<void> {
    const startPromise = connection.start();
    this.connectionStartPromises.set(connection, startPromise);
    try {
      await startPromise;
    } finally {
      this.connectionStartPromises.delete(connection);
    }
  }

  private async cleanupFailedConnections(): Promise<void> {
    this.isCleaningUpConnections = true;
    try {
      await Promise.allSettled([...this.connectionStartPromises.values()]);
      await this.stopConnection(this.dataConnection, "DataHub");
      await this.stopConnection(this.alarmConnection, "AlarmHub");
      await this.stopConnection(this.configConnection, "ConfigHub");
    } finally {
      this.dataConnection = null;
      this.alarmConnection = null;
      this.configConnection = null;
      this.isCleaningUpConnections = false;
    }
  }

  private handleHubClosed(): Promise<void> {
    if (this.disconnectRequested || this.isCleaningUpConnections) {
      return Promise.resolve();
    }
    if (this.connectionLossPromise) return this.connectionLossPromise;

    void this.handleReconnect();
    this.connectionLossPromise = (async () => {
      if (this.connectPromise) await this.connectPromise;
      if (this.disconnectRequested || this.isCleaningUpConnections) return;

      await this.cleanupFailedConnections();
    })().finally(() => {
      this.connectionLossPromise = null;
    });

    return this.connectionLossPromise;
  }

  private setupDataEventHandlers(): void {
    if (!this.dataConnection) return;

    this.dataConnection.onclose(() => {
      logger.warn("SignalR DataHub connection closed");
      this.messageHandler.handleRelayState(false);
      void this.handleHubClosed();
    });

    this.dataConnection.onreconnecting(() => {
      logger.info("SignalR DataHub connection lost, attempting to reconnect...");
      this.messageHandler.handleRelayState(false);
    });

    this.dataConnection.onreconnected(async () => {
      logger.info("SignalR DataHub connection reestablished");
      this.reconnectAttempts = 0;

      await this.authenticateWithDataHub();
      this.messageHandler.handleRelayState(await this.subscribeToStorageCollections());
    });

    this.dataConnection.on(HubEvent.DataUpdate, (data: unknown) => {
      logger.debug("Received dataUpdate from SignalR:", data);
      this.messageHandler.handleDataUpdate(data);
    });

    this.dataConnection.on(HubEvent.Create, (data: unknown) => {
      logger.debug("Received create from SignalR:", data);
      this.messageHandler.handleStorageCreate(data);
    });

    this.dataConnection.on(HubEvent.Update, (data: unknown) => {
      logger.debug("Received update from SignalR:", data);
      this.messageHandler.handleStorageUpdate(data);
    });

    this.dataConnection.on(HubEvent.Delete, (data: unknown) => {
      logger.debug("Received delete from SignalR:", data);
      this.messageHandler.handleStorageDelete(data);
    });

    // Handle in-app notification events. The relayed copy names the recipient as a second
    // argument because the payload itself has no user id.
    this.dataConnection.on(
      HubEvent.NotificationCreated,
      (data: unknown, subjectId?: string, kind?: string) => {
        logger.debug("Received notificationCreated from SignalR:", data);
        this.messageHandler.handleNotificationCreated(data, subjectId, kind);
      }
    );

    this.dataConnection.on(
      HubEvent.NotificationArchived,
      (data: unknown, subjectId?: string, kind?: string) => {
        logger.debug("Received notificationArchived from SignalR:", data);
        this.messageHandler.handleNotificationArchived(data, subjectId, kind);
      }
    );

    this.dataConnection.on(
      HubEvent.NotificationUpdated,
      (data: unknown, subjectId?: string, kind?: string) => {
        logger.debug("Received notificationUpdated from SignalR:", data);
        this.messageHandler.handleNotificationUpdated(data, subjectId, kind);
      }
    );

    this.dataConnection.on(HubEvent.TrackerUpdate, (data: unknown) => {
      logger.debug("Received trackerUpdate from SignalR:", data);
      this.messageHandler.handleTrackerUpdate(data);
    });

    this.dataConnection.on(HubEvent.TrackerDefinitionUpdate, (data: unknown) => {
      logger.debug("Received trackerDefinitionUpdate from SignalR:", data);
      this.messageHandler.handleTrackerDefinitionUpdate(data);
    });
  }

  private setupAlarmEventHandlers(): void {
    if (!this.alarmConnection) return;

    this.alarmConnection.onclose(() => {
      logger.warn("SignalR AlarmHub connection closed");
      void this.handleHubClosed();
    });

    this.alarmConnection.onreconnecting(() => {
      logger.info("SignalR AlarmHub connection lost, attempting to reconnect...");
    });

    this.alarmConnection.onreconnected(async () => {
      logger.info("SignalR AlarmHub connection reestablished");
      this.reconnectAttempts = 0;

      await this.subscribeToAlarmHub();
    });

    this.alarmConnection.on(HubEvent.Announcement, (message: unknown) => {
      logger.debug("Received announcement from SignalR:", message);
      this.messageHandler.handleAnnouncement(message);
    });

    this.alarmConnection.on(HubEvent.TreatmentAnnouncement, (announcement: unknown) => {
      this.messageHandler.handleTreatmentAnnouncement(announcement);
    });

    this.alarmConnection.on(HubEvent.Notification, (notification: unknown) => {
      logger.debug("Received notification from SignalR:", notification);
      this.messageHandler.handleNotification(notification);
    });

    this.alarmConnection.on(HubEvent.Alarm, (alarm: unknown) => {
      logger.debug("Received alarm from SignalR:", alarm);
      this.messageHandler.handleAlarm("alarm", alarm);
    });

    this.alarmConnection.on(HubEvent.UrgentAlarm, (alarm: unknown) => {
      logger.debug("Received urgent_alarm from SignalR:", alarm);
      this.messageHandler.handleAlarm("urgent_alarm", alarm);
    });

    this.alarmConnection.on(HubEvent.ClearAlarm, (clear: unknown) => {
      logger.debug("Received clear_alarm from SignalR:", clear);
      this.messageHandler.handleClearAlarm(clear);
    });

    this.alarmConnection.on(HubEvent.OverlayClearAlarm, (clear: unknown) => {
      this.messageHandler.handleOverlayClearAlarm(clear);
    });

    this.alarmConnection.on(HubEvent.EngineAlarm, (alarm: unknown) => {
      this.messageHandler.handleEngineAlarm("alarm", alarm);
    });

    this.alarmConnection.on(HubEvent.EngineUrgentAlarm, (alarm: unknown) => {
      this.messageHandler.handleEngineAlarm("urgent_alarm", alarm);
    });

    this.alarmConnection.on(HubEvent.EngineClearAlarm, (clear: unknown) => {
      this.messageHandler.handleEngineClearAlarm(clear);
    });
  }

  private setupConfigEventHandlers(): void {
    if (!this.configConnection) return;

    this.configConnection.onclose(() => {
      logger.warn("SignalR ConfigHub connection closed");
      void this.handleHubClosed();
    });

    this.configConnection.onreconnecting(() => {
      logger.info("SignalR ConfigHub connection lost, attempting to reconnect...");
    });

    this.configConnection.onreconnected(async () => {
      logger.info("SignalR ConfigHub connection reestablished");
      this.reconnectAttempts = 0;
      await this.subscribeToConfigHub();
    });

    this.configConnection.on(HubEvent.SyncProgress, (data: unknown) => {
      logger.debug("Received syncProgress from SignalR:", data);
      this.messageHandler.handleSyncProgress(data);
    });

    this.configConnection.on(HubEvent.ConfigChanged, (data: unknown) => {
      logger.debug("Received configChanged from SignalR:", data);
      this.messageHandler.handleConfigChanged(data);
    });
  }

  private async subscribeToConfigHub(): Promise<void> {
    if (!this.configConnection) return;

    try {
      logger.info("Subscribing to all config changes...");
      await this.configConnection.invoke("SubscribeAll");
      logger.info("Successfully subscribed to ConfigHub");
    } catch (error) {
      logger.error("Error subscribing to ConfigHub:", error);
      SignalRClient.rethrowIfClosed(this.configConnection, error);
    }
  }

  private async authenticateWithDataHub(): Promise<void> {
    if (!this.dataConnection) return;
    if (!this.instanceKey) {
      throw new Error("INSTANCE_KEY is not configured for the websocket bridge");
    }
    try {
      const secretHash = createHash("sha256").update(this.instanceKey).digest("hex").toLowerCase();

      const authData = {
        client: "websocket-bridge",
        secret: secretHash,
        history: 24,
      };

      logger.info("Authenticating with SignalR DataHub...");
      const authResult = await this.dataConnection.invoke("Authorize", authData);

      if (authResult?.success) {
        logger.info("Successfully authenticated with SignalR DataHub");
      } else {
        logger.warn("SignalR DataHub authentication failed:", authResult);
      }
    } catch (error) {
      logger.error("Error authenticating with SignalR DataHub:", error);
      SignalRClient.rethrowIfClosed(this.dataConnection, error);
    }
  }

  /** Resolves true once the hub has subscribed this connection to the tenant's storage events. */
  private async subscribeToStorageCollections(): Promise<boolean> {
    if (!this.dataConnection) return false;

    try {
      // No list asks the hub for every category it lets this connection read.
      logger.info("Subscribing to storage collections");
      const subscribeResult = await this.dataConnection.invoke("Subscribe", {});

      if (subscribeResult?.success) {
        logger.info("Successfully subscribed to storage collections:", subscribeResult.collections);
        return true;
      } else {
        logger.warn("Failed to subscribe to some storage collections:", subscribeResult);
      }
    } catch (error) {
      logger.error("Error subscribing to storage collections:", error);
      SignalRClient.rethrowIfClosed(this.dataConnection, error);
    }
    return false;
  }

  private async subscribeToAlarmHub(): Promise<void> {
    if (!this.alarmConnection) return;
    if (!this.instanceKey) {
      throw new Error("INSTANCE_KEY is not configured for the websocket bridge");
    }

    try {
      const secretHash = createHash("sha256").update(this.instanceKey).digest("hex").toLowerCase();

      logger.info("Subscribing to SignalR AlarmHub...");
      const subscribeResult = await this.alarmConnection.invoke("Subscribe", {
        secret: secretHash,
      });

      if (subscribeResult?.success) {
        logger.info("Successfully subscribed to SignalR AlarmHub");
        await this.messageHandler.handleAlarmRelay();
      } else {
        logger.warn("SignalR AlarmHub subscription failed:", subscribeResult);
      }
    } catch (error) {
      logger.error("Error subscribing to SignalR AlarmHub:", error);
      SignalRClient.rethrowIfClosed(this.alarmConnection, error);
    }
  }

  /**
   * A hub that closes the connection under a call made while connecting refused the connection, as
   * the API does for a tenant other than the one the client expects; that fails the connect.
   */
  private static rethrowIfClosed(connection: HubConnection | null, error: unknown): void {
    if (connection?.state !== "Connected") throw error;
  }

  private async handleReconnect(isSetupRequired = false): Promise<void> {
    if (this.disconnectRequested || this.isCleaningUpConnections) return;
    if (this.reconnectTimer) return;

    this.reconnectAttempts++;
    const delay = Math.min(
      this.reconnectDelay * Math.pow(2, this.reconnectAttempts - 1),
      this.maxReconnectDelay
    );

    const attemptLabel = isSetupRequired
      ? `setup pending, attempt ${this.reconnectAttempts}`
      : `attempt ${this.reconnectAttempts}`;
    logger.info(`Attempting to reconnect to SignalR hub in ${delay}ms (${attemptLabel})`);

    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = null;
      void (async () => {
        if (this.connectPromise) await this.connectPromise;
        if (this.connectionLossPromise) await this.connectionLossPromise;
        if (this.disconnectRequested || this.reconnectTimer || this.isConnected()) {
          return;
        }
        if (this.confirmReconnect && !(await this.confirmReconnect().catch(() => false))) {
          void this.handleReconnect();
          return;
        }
        await this.connect();
      })();
    }, delay);
  }

  async disconnect(): Promise<void> {
    this.disconnectRequested = true;

    if (this.reconnectTimer) {
      clearTimeout(this.reconnectTimer);
      this.reconnectTimer = null;
    }

    await this.connectPromise;
    await this.connectionLossPromise;
    await this.cleanupFailedConnections();
  }

  private async stopConnection(connection: HubConnection | null, name: string): Promise<void> {
    if (!connection || connection.state === "Disconnected") return;

    if (connection.state === "Connecting") {
      logger.warn(`Skipping stop for SignalR ${name}: connection is still starting`);
      return;
    }

    try {
      await connection.stop();
      logger.info(`SignalR ${name} connection stopped`);
    } catch (error) {
      logger.error(`Error stopping SignalR ${name} connection:`, error);
    }
  }

  isConnected(): boolean {
    const dataConnected = this.dataConnection !== null && this.dataConnection.state === "Connected";
    const alarmConnected =
      !this.alarmHubUrl ||
      (this.alarmConnection !== null && this.alarmConnection.state === "Connected");
    const configConnected =
      !this.configHubUrl ||
      (this.configConnection !== null && this.configConnection.state === "Connected");

    return dataConnected && alarmConnected && configConnected;
  }

  /**
   * The tenant's alarm still sounding, from the API's AlarmHub, as an `/alarm` subscriber hears it.
   * Null when nothing sounds or the AlarmHub connection isn't open.
   */
  async currentAlarm(): Promise<{ event: AlarmEvent; alarm: Payload } | null> {
    if (!this.alarmConnection || this.alarmConnection.state !== "Connected") {
      logger.warn("Cannot replay the sounding alarm: AlarmHub connection not open");
      return null;
    }
    const notify = await this.alarmConnection.invoke<unknown>("CurrentAlarm");
    return notify ? this.asHeard(notify) : null;
  }

  private asHeard(notify: unknown): { event: AlarmEvent; alarm: Payload } {
    const event: AlarmEvent =
      fieldsOf(notify).level === AlarmLevel.Urgent ? "urgent_alarm" : "alarm";
    return { event, alarm: this.messageHandler.translateAlarm(event, notify) };
  }

  /**
   * What the API says of the tenant's v2 alarms. Null while the AlarmHub connection isn't open: the
   * bridge asks once it is.
   */
  async overlayAlarms(): Promise<OverlayAlarms | null> {
    if (this.alarmConnection?.state !== "Connected") return null;
    const answer = await this.alarmConnection.invoke<unknown>("OverlayAlarms");
    if (!isRecord(answer)) return null;
    const { cleared, sounding } = answer;
    return {
      cleared: cleared === true,
      sounding: Array.isArray(sounding) ? sounding.map((alarm) => this.asHeard(alarm)) : [],
    };
  }

  /**
   * Forward an alarm ack to the API's AlarmHub. The v3 `/alarm` namespace receives positional `ack`
   * events from AAPS and relays them here so the silence propagates server-side, naming the
   * subscriber it is for. No-op when the AlarmHub connection isn't open. Failures are logged and
   * swallowed — a dropped ack just means the alarm isn't silenced server-side, not a bridge
   * failure.
   */
  async invokeAlarmAck(
    level: number,
    group: string,
    silenceTime: number,
    subscriber: AlarmAckSubscriber
  ): Promise<void> {
    if (!this.alarmConnection || this.alarmConnection.state !== "Connected") {
      logger.warn("Cannot forward alarm ack: AlarmHub connection not open");
      return;
    }
    try {
      await this.alarmConnection.invoke("AckFor", level, group, silenceTime, {
        subjectId: subscriber.subjectId ?? null,
        grantId: subscriber.grantId ?? null,
      });
      logger.info(
        `Forwarded alarm ack to AlarmHub: level=${level} group=${group} silence=${silenceTime}ms`
      );
    } catch (error) {
      logger.error("Error forwarding alarm ack to AlarmHub:", error);
    }
  }
}

export default SignalRClient;
