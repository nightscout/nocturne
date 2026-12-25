// WebSocket integration types using existing API client types
import type {
  Entry,
  Treatment,
  TrackerInstanceDto,
  TrackerRealtimeAction,
  InAppNotificationDto,
  SyncPhase,
} from "@nocturne/api-client";

// Re-export API client types for convenience
export type { Entry, Treatment };

// WebSocket connection states
export type WebSocketConnectionStatus =
  // No connection has been attempted yet. Distinct from 'disconnected', which
  // is a connection that was attempted and is now down: the store connects only
  // after its historical fetch resolves, and reporting that wait as a drop is
  // what made the dashboard flash "Connection Error" on a slow page load.
  | "idle"
  | "connecting"
  | "connected"
  | "disconnected"
  | "reconnecting"
  // The API's read policy denied this viewer realtime for the tenant. Terminal,
  // and not a fault: the UI shows "no live updates" rather than an error.
  | "unauthorized"
  | "error";

// WebSocket client configuration
export interface WebSocketConfig {
  url: string;
  /** The bridge namespace the socket joins, such as `/overview`; the tenant namespace when absent. */
  namespace?: string;
  /**
   * The path of the BFF route that mints this namespace's handshake ticket; `/realtime/ticket` when
   * absent.
   */
  ticketPath?: string;
  /**
   * The host is a public share, which has no realtime feed and no current therapy state: the client
   * never asks for a ticket or opens a socket.
   */
  shareHost?: boolean;
  reconnectAttempts: number;
  reconnectDelay: number;
  maxReconnectDelay: number;
  pingTimeout: number;
  pingInterval: number;
}

// Connection info from WebSocketBridge
export interface ConnectionInfo {
  clientId: string;
  serverTime: string;
  version: string;
}

// WebSocket event payloads based on WebSocketBridge message formats
export interface DataUpdateEvent {
  data: Entry[];
}

export interface StorageEvent {
  colName: string;
  /** Unvalidated: the collection decides the shape, so consumers narrow it. */
  doc: unknown;
  /** The v4 model a native record broadcast carries; absent on a legacy collection event. */
  recordType?: string;
  /** The removed record's id on a native record delete, which carries no `doc`. */
  id?: string;
  /** How many records a delete too large to name each of them removed. */
  deletedCount?: number;
}

export interface AnnouncementEvent {
  message: string;
  title?: string;
  level?: string;
  timestamp?: string;
}

export interface AlarmEvent {
  level: string;
  title?: string;
  message?: string;
  plugin?: string;
  timestamp?: string;
  key?: string;
}

export interface TrackerUpdateEvent {
  action: TrackerRealtimeAction;
  instance: TrackerInstanceDto;
}

export interface TrackerDefinitionUpdateEvent {
  definitionId: string;
}

export interface NotificationUpdateEvent {
  action: "created" | "archived" | "updated";
  notification: InAppNotificationDto;
}

export type SyncMessageType =
  | "Authenticating"
  | "FetchingData"
  | "ProcessingDataType"
  | "PublishingDataType"
  | "SyncComplete"
  | "SyncFailed";

export interface SyncProgressEvent {
  connectorId: string;
  connectorName: string;
  phase: SyncPhase;
  errorMessage: string | null;
  timestamp: string;
  messageType: SyncMessageType | null;
  messageParams: Record<string, string> | null;
}

// WebSocket client statistics
export interface WebSocketStats {
  connectedClients: number;
  uptime: number;
  serverPort: number;
  lastMessageTime?: number;
  messageCount: number;
  reconnectCount: number;
}

// WebSocket event handlers type map
export interface WebSocketEventHandlers {
  connect: (info: ConnectionInfo) => void;
  disconnect: (reason: string) => void;
  connect_error: (error: Error) => void;
  reconnect: (attemptNumber: number) => void;
  reconnect_failed: () => void;
  connect_ack: (info: ConnectionInfo) => void;
  /** The bridge lost the API for a while and has it back: no event tells what changed meanwhile. */
  relay_returned: () => void;

  // Data events
  dataUpdate: (event: DataUpdateEvent) => void;
  create: (event: StorageEvent) => void;
  update: (event: StorageEvent) => void;
  delete: (event: StorageEvent) => void;

  // Notification events
  announcement: (event: AnnouncementEvent) => void;
  alarm: (event: AlarmEvent) => void;
  clear_alarm: () => void;

  // Tracker events
  trackerUpdate: (event: TrackerUpdateEvent) => void;
  trackerDefinitionUpdate: (event: TrackerDefinitionUpdateEvent) => void;

  // In-app notification events
  notificationCreated: (notification: InAppNotificationDto) => void;
  notificationArchived: (notification: InAppNotificationDto) => void;
  notificationUpdated: (notification: InAppNotificationDto) => void;

  // Sync progress events
  syncProgress: (event: SyncProgressEvent) => void;

  /** A tenant the `/overview` socket follows changed. The ping carries nothing worth reading. */
  overviewUpdate: () => void;
}

// Error types
export interface WebSocketError {
  type: "connection" | "authentication" | "message" | "timeout";
  message: string;
  timestamp: number;
  details?: unknown;
}
