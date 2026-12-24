/** `NotificationBase.Level` as the API sends it. */
export const AlarmLevel = {
  Warn: 1,
  Urgent: 2,
} as const;

/**
 * The hub events the bridge listens for: the API's `HubEvent`, by the same member names. A copy,
 * because the built bridge runs without the generated client; `constants.test.ts` compares the two.
 */
export const HubEvent = {
  DataUpdate: "dataUpdate",
  Create: "create",
  Update: "update",
  Delete: "delete",
  NotificationCreated: "notificationCreated",
  NotificationArchived: "notificationArchived",
  NotificationUpdated: "notificationUpdated",
  TrackerUpdate: "trackerUpdate",
  TrackerDefinitionUpdate: "trackerDefinitionUpdate",
  Announcement: "announcement",
  /**
   * An announcement someone wrote as a treatment. Unlike the `announcement` raised through v2
   * notifications, only `/alarm` clients that may read treatments hear it, as `announcement`.
   */
  TreatmentAnnouncement: "treatment_announcement",
  Notification: "notification",
  Alarm: "alarm",
  UrgentAlarm: "urgent_alarm",
  ClearAlarm: "clear_alarm",
  OverlayClearAlarm: "overlay_clear_alarm",
  /**
   * The alert engine's alarms, as distinct from the legacy ones above. The bridge relays them to the
   * `/alarm` namespace only: the web app shows engine alerts as in-app notifications instead.
   */
  EngineAlarm: "engine_alarm",
  EngineUrgentAlarm: "engine_urgent_alarm",
  EngineClearAlarm: "engine_clear_alarm",
  SyncProgress: "syncProgress",
  ConfigChanged: "configChanged",
} as const;

/**
 * Environment variable names for the WebSocket Bridge
 */
export const EnvironmentVariables = {
  SocketIoPort: "SOCKETIO_PORT",
  HealthPort: "HEALTH_PORT",
  CorsOrigins: "CORS_ORIGINS",
  LogLevel: "LOG_LEVEL",
  NodeEnv: "NODE_ENV",
} as const;
