/**
 * Frontend dictionary for connector property keys. Maps backend ConnectorPropertyKey enum values to
 * categories. The words each key shows are in `connector-property-labels.svelte.ts`.
 */

export type PropertyCategory = "General" | "Credentials" | "Sync" | "Advanced";

/**
 * One entry per backend ConnectorPropertyKey; ConnectorPropertyMetaMirrorTests reads this file and
 * that enum and fails if the two sets differ.
 */
export const connectorPropertyMeta = {
  // Base configuration
  TimezoneOffset: { category: "Advanced" },
  Enabled: { category: "General" },
  MaxRetryAttempts: { category: "Advanced" },
  BatchSize: { category: "Advanced" },
  SyncIntervalMinutes: { category: "Sync" },

  // Sync toggles
  SyncGlucose: { category: "Sync" },
  SyncManualBG: { category: "Sync" },
  SyncBoluses: { category: "Sync" },
  SyncBasalInjections: { category: "Sync" },
  SyncCarbIntake: { category: "Sync" },
  SyncBolusCalculations: { category: "Sync" },
  SyncNotes: { category: "Sync" },
  SyncDeviceEvents: { category: "Sync" },
  SyncStateSpans: { category: "Sync" },
  SyncTempBasals: { category: "Sync" },
  SyncProfiles: { category: "Sync" },
  SyncDeviceStatus: { category: "Sync" },
  SyncActivity: { category: "Sync" },
  SyncFood: { category: "Sync" },
  SyncSteps: { category: "Sync" },
  SyncHeartRate: { category: "Sync" },
  SyncBodyWeight: { category: "Sync" },
  SyncSleep: { category: "Sync" },
  SyncHydration: { category: "Sync" },
  NutritionAsCarbs: { category: "Sync" },
  NutritionToLoops: { category: "Sync" },

  // Common credentials
  Username: { category: "Credentials" },
  Password: { category: "Credentials" },
  Email: { category: "Credentials" },
  ClientId: { category: "Credentials" },
  ImportFrom: { category: "Sync" },
  PreviewOnly: { category: "Advanced" },
  GrantedScopes: { category: "Credentials" },

  // Common server/region
  Server: { category: "General" },
  Region: { category: "General" },

  // Common connection
  PatientId: { category: "Credentials" },
  UserId: { category: "Credentials" },
  PatientUsername: { category: "Credentials" },
  RefreshToken: { category: "Credentials" },
  RefreshTokenUsername: { category: "Credentials" },

  // Nightscout-specific
  Url: { category: "General" },
  RealtimeUrl: { category: "Advanced" },
  ApiSecret: { category: "Credentials" },
  MaxCount: { category: "Advanced" },
  HistoryDays: { category: "Sync" },

  // Glooko-specific
  UseV3Api: { category: "Advanced" },
  UseSsv2Sync: { category: "Advanced" },
  V3IncludeCgmBackfill: { category: "Advanced" },
  AutoClockCorrection: { category: "Advanced" },

  // MyLife-specific
  ServiceUrl: { category: "Advanced" },
  EnableMealCarbConsolidation: { category: "Advanced" },
  EnableTempBasalConsolidation: { category: "Advanced" },
  TempBasalConsolidationWindowMinutes: { category: "Advanced" },
  AppPlatform: { category: "Advanced" },
  AppVersion: { category: "Advanced" },

  // MyFitnessPal and Glooko
  LookbackDays: { category: "Sync" },

  // CareLink-specific
  CountryCode: { category: "General" },
  LanguageCode: { category: "General" },

  // Tandem-specific
  PumpSerialNumber: { category: "General" },
  FetchAllEventTypes: { category: "Advanced" },
  IgnoreZeroUnitBasal: { category: "Advanced" },
  TimeZoneId: { category: "General" },
  // OAuth and Webhooks
  AccessToken: { category: "Credentials" },
  WebhookEnabled: { category: "Sync" },
  WebhookSecret: { category: "Credentials" },
  // Status thresholds
  ActiveThresholdMinutes: { category: "Advanced" },
  StaleThresholdMinutes: { category: "Advanced" },
  // Write-back
  WriteBackEnabled: { category: "Advanced" },
  WriteBackBatchSize: { category: "Advanced" },
  GlucoseProcessing: { category: "Advanced" },
} satisfies Record<string, { category: PropertyCategory }>;

/** String key names, taken from the entries above. */
export type ConnectorPropertyKeyName = keyof typeof connectorPropertyMeta;

/** Whether the table holds the key, which is not a name an object inherits. */
export function isConnectorPropertyKey(key: string): key is ConnectorPropertyKeyName {
  return Object.hasOwn(connectorPropertyMeta, key);
}
