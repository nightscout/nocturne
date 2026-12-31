import {
  connectorPropertyMeta,
  isConnectorPropertyKey,
  type ConnectorPropertyKeyName,
  type PropertyCategory,
} from "./connectorPropertyMeta";
import { hoursText, minutesText } from "#lib/utils/count-phrases.svelte.js";

export type PropertyMeta = {
  label: string;
  description: string;
  category: PropertyCategory;
  /** What to call each value of a property the schema offers as a choice, keyed by the value. */
  optionLabels?: Record<string, string>;
  /** Stands in for `description` where the schema offers the property as a choice. */
  choiceDescription?: string;
};

type PropertyLabels = Omit<PropertyMeta, "category">;

function propertyLabels(): Record<ConnectorPropertyKeyName, PropertyLabels> {
  return {
    TimezoneOffset: {
      label: "Timezone offset",
      description: "Hours offset from UTC for timestamp adjustments",
    },
    Enabled: {
      label: "Enabled",
      description: "Whether this connector is active and syncing data",
    },
    MaxRetryAttempts: {
      label: "Max attempts",
      description: "Total connection attempts per sync before giving up (minimum 1)",
    },
    BatchSize: {
      label: "Batch size",
      description: "Number of records to process per batch",
    },
    SyncIntervalMinutes: {
      label: "Sync interval",
      description: "How often to sync data from the source (in minutes)",
      optionLabels: {
        1: minutesText(1),
        5: minutesText(5),
        60: hoursText(1),
        240: hoursText(4),
      },
      choiceDescription: "How often to sync data from the source",
    },
    SyncGlucose: {
      label: "Sync glucose",
      description: "Sync continuous glucose monitor (CGM) readings",
    },
    SyncManualBG: {
      label: "Sync manual BG",
      description: "Sync manual blood glucose meter readings",
    },
    SyncBoluses: {
      label: "Sync boluses",
      description: "Sync insulin bolus delivery records",
    },
    SyncBasalInjections: {
      label: "Sync basal injections",
      description: "Sync long-acting basal insulin injections",
    },
    SyncCarbIntake: {
      label: "Sync carb intake",
      description: "Sync carb intake entries",
    },
    SyncBolusCalculations: {
      label: "Sync bolus calculations",
      description: "Sync bolus calculator recommendations and inputs",
    },
    SyncNotes: {
      label: "Sync notes",
      description: "Sync user notes and annotations",
    },
    SyncDeviceEvents: {
      label: "Sync device events",
      description: "Sync device-specific events such as prime, rewind, and calibration",
    },
    SyncStateSpans: {
      label: "Sync state spans",
      description:
        "Sync device state periods like suspend, resume, and mode changes. Turning this off also declines the active-profile and basal-program periods, so the therapy timeline and chart bands lose them.",
    },
    SyncTempBasals: {
      label: "Sync temp basals",
      description: "Sync temporary basal rate adjustments",
    },
    SyncProfiles: {
      label: "Sync profiles",
      description: "Sync basal rate profiles and settings",
    },
    SyncDeviceStatus: {
      label: "Sync device status",
      description: "Sync device status updates including battery and reservoir levels",
    },
    SyncActivity: {
      label: "Sync activity",
      description: "Sync activity and exercise data",
    },
    SyncFood: {
      label: "Sync food",
      description: "Sync food database entries and meal records",
    },
    SyncSteps: {
      label: "Sync steps",
      description: "Sync step-count measurements",
    },
    SyncHeartRate: {
      label: "Sync heart rate",
      description: "Sync heart-rate measurements",
    },
    SyncBodyWeight: {
      label: "Sync body weight",
      description: "Sync body-weight measurements",
    },
    SyncSleep: {
      label: "Sync sleep",
      description: "Sync sleep sessions",
    },
    SyncHydration: {
      label: "Sync fluid intake",
      description: "Sync the fluid you drink",
    },
    NutritionAsCarbs: {
      label: "Count meals as carbs",
      description:
        "Record each meal as carbs that count toward carbs on board. Use this only if you record carbs only in this service. If a pump or loop also records your carbs, the carbs count two times.",
    },
    NutritionToLoops: {
      label: "Send meals to my loop",
      description:
        "Let a loop or a follower app that reads treatments from Nocturne get a meal that Nocturne imports not more than 30 minutes after you ate it. If you also enter the carbs of a meal in your loop, the loop can count that meal two times.",
    },
    Username: {
      label: "Username",
      description: "Account username for authentication",
    },
    Password: {
      label: "Password",
      description: "Account password for authentication",
    },
    Email: {
      label: "Email",
      description: "Email address for account sign-in",
    },
    ClientId: {
      label: "Client ID",
      description: "OAuth client identifier issued by the provider",
    },
    ImportFrom: {
      label: "Import from",
      description: "Earliest date to retrieve from the provider",
    },
    PreviewOnly: {
      label: "Preview only",
      description: "Inspect available data before enabling imports",
    },
    GrantedScopes: {
      label: "Granted scopes",
      description: "OAuth permissions granted by the provider",
    },
    Server: {
      label: "Server",
      description: "Server region (US, EU, or other regional endpoint)",
      optionLabels: {
        Auto: "Automatic",
      },
    },
    Region: {
      label: "Region",
      description: "Regional server endpoint",
    },
    PatientId: {
      label: "Patient ID",
      description: "Patient identifier for follower or caregiver accounts",
    },
    UserId: {
      label: "Shared user ID (optional)",
      description:
        "Keep this empty to get your own data. To get the data of a different person who shares it with this account, enter that person's user ID. Do not enter an email address.",
    },
    PatientUsername: {
      label: "Patient username",
      description: "Username of the patient to follow when the account follows more than one",
    },
    RefreshToken: {
      label: "Refresh token",
      description: "Long-lived token used in place of the password once issued",
    },
    RefreshTokenUsername: {
      label: "Refresh token account",
      description: "Username the stored refresh token was issued for",
    },
    Url: {
      // @wc-include
      label: "URL",
      description: "Site URL (for example, https://yoursite.herokuapp.com)",
    },
    RealtimeUrl: {
      label: "Realtime URL",
      description:
        "Optional Nightscout origin used for live Socket.IO updates when the data URL is an adapter",
    },
    ApiSecret: {
      label: "API secret",
      description: "The API_SECRET of the site",
    },
    MaxCount: {
      label: "Max count",
      description: "Maximum number of records to fetch per request",
    },
    HistoryDays: {
      label: "History to import",
      description: "How many days of history Nocturne imports the first time",
      optionLabels: {
        30: "Last 30 days",
        90: "Last 90 days",
        365: "Last year",
        0: "All history",
      },
      choiceDescription:
        "How much history Nocturne imports the first time. A shorter range is imported sooner. To add older history later, run an import with a date range from Move from Nightscout in Settings.",
    },
    UseV3Api: {
      label: "Use V3 API",
      description: "Use the newer Glooko V3 API for data retrieval",
    },
    UseSsv2Sync: {
      label: "Use Granular Sync (Experimental)",
      description:
        "Sync each kind of data from its own Glooko feed, resuming where the last sync stopped instead of re-reading a date window. Imports pen injections, app-logged doses, extended boluses and more. It also imports daily steps and resting heart rate. Replaces the V3 API setting when on.",
    },
    V3IncludeCgmBackfill: {
      label: "Include CGM backfill",
      description: "Include historical CGM data when using V3 API",
    },
    AutoClockCorrection: {
      label: "Automatic clock correction",
      description:
        "Let device-clock evidence from the account correct imported timestamps and keep the timezone timeline current",
    },
    ServiceUrl: {
      label: "Service URL",
      description: "MyLife service endpoint URL",
    },
    EnableMealCarbConsolidation: {
      label: "Consolidate meal carbs",
      description:
        "Join a carb entry to the bolus of the same meal. If this is off, Nocturne can count the carbs of one meal twice.",
    },
    AppPlatform: {
      label: "App platform",
      description: "Mobile platform identifier (iOS/Android)",
    },
    AppVersion: {
      label: "App version",
      description: "Mobile app version string",
    },
    LookbackDays: {
      label: "Lookback days",
      description: "How many days back each sync reaches",
    },
    CountryCode: {
      label: "Country code",
      description: "Two-letter country code of the CareLink account",
    },
    LanguageCode: {
      label: "Language code",
      description: "Two-letter language code of the CareLink account",
    },
    PumpSerialNumber: {
      label: "Pump serial number",
      description: "Serial number of the pump to follow when the account has more than one",
    },
    FetchAllEventTypes: {
      label: "Fetch all event types",
      description: "Read every pump history event type rather than the default filtered set",
    },
    IgnoreZeroUnitBasal: {
      label: "Ignore zero-unit basal",
      description: "Skip basal entries that resolve to a near-zero rate",
    },
    TimeZoneId: {
      label: "Pump time zone",
      description:
        "The IANA time zone of the pump clock, for example America/Los_Angeles. Daylight saving time changes apply automatically. If you leave this empty, the timezone offset applies. If that is 0 too, your Timezone history applies. If you have no history, your Timezone setting applies.",
    },
    AccessToken: {
      label: "Access token",
      description: "OAuth access token for the service",
    },
    WebhookEnabled: {
      label: "Webhook enabled",
      description: "Enable real-time updates via webhooks",
    },
    WebhookSecret: {
      label: "Webhook secret",
      description: "Secret key for validating webhook requests",
    },
    ActiveThresholdMinutes: {
      label: "Active threshold (minutes)",
      description: "Minutes without new data before status changes from active to stale",
    },
    StaleThresholdMinutes: {
      label: "Stale threshold (minutes)",
      description: "Minutes without new data before status changes from stale to inactive",
    },
    WriteBackEnabled: {
      label: "Enable write-back",
      description: "Send the records you add or change in Nocturne to the source",
    },
    WriteBackBatchSize: {
      label: "Write-back batch size",
      description: "Number of records to write back per batch",
    },
    GlucoseProcessing: {
      label: "Glucose processing",
      description: "How the connector labels its glucose readings (smoothed or unsmoothed)",
    },
  };
}

/** Words that replace the shared ones on one connector's form, by lowercase connector id. */
function connectorPropertyLabels(
  connectorId: string
): Partial<Record<ConnectorPropertyKeyName, Partial<PropertyLabels>>> {
  switch (connectorId.toLowerCase()) {
    case "eversense":
      return {
        Username: {
          description:
            "Enter the email address of an Eversense NOW account that follows the person who wears the sensor. Eversense NOW is the app that family and friends use to see the readings. Nocturne does not read data from Eversense DMS, the Eversense reports website.",
        },
        PatientUsername: {
          label: "Patient username (optional)",
          description:
            "Keep this empty if the account follows only one person. If the account follows more than one person, select Show people and choose one, or enter the email address of the person.",
        },
        Server: {
          description:
            "The country of the Eversense account: the United States, or any other country",
          optionLabels: {
            US: "United States (US)",
            OUS: "Outside the United States (OUS)",
          },
        },
      };
    case "librelinkup":
      return {
        PatientId: {
          label: "Patient ID (optional)",
          description:
            "Keep this empty if the account can see the data of only one person. If it can see the data of more than one person, select Show people and choose the person whose data you want. You can also enter the full name of the person, as LibreLinkUp shows it.",
        },
      };
    case "carelink":
      return {
        PatientId: {
          label: "Patient ID (optional)",
          description:
            "Keep this empty if the account can see the data of only one person. If it can see the data of more than one person, enter the CareLink username of the person whose data you want. That person can give you the username.",
        },
      };
    case "mylife":
      return {
        PatientId: {
          label: "Patient ID (optional)",
          description:
            "Keep this empty if the account shows only one person. If the account shows more than one person, enter the email address or the mylife patient ID of the person whose data you want.",
        },
      };
    case "nightscout":
      return {
        ApiSecret: {
          description:
            "The API_SECRET of the site. Nightscout gives the configuration of AAPS 4 only to an access token. To see it, keep the API secret here and add ?token= and the access token to the URL.",
        },
      };
    case "twiist":
      return {
        PatientId: {
          label: "Patient ID (optional)",
          description:
            "Keep this empty if the account follows only one person. If the account follows more than one person, enter the Twiist patient ID of the person whose data you want.",
        },
      };
    default:
      return {};
  }
}

function propertyMetaFor(key: string, connectorId: string | undefined): PropertyMeta | undefined {
  if (!isConnectorPropertyKey(key)) return undefined;
  return {
    ...propertyLabels()[key],
    ...(connectorId ? connectorPropertyLabels(connectorId)[key] : undefined),
    ...connectorPropertyMeta[key],
  };
}

/**
 * Convert PascalCase/camelCase to Title Case with spaces. Used as fallback for unknown property
 * keys.
 */
export function formatPropertyName(name: string): string {
  return name
    .replace(/([A-Z])/g, " $1")
    .replace(/^./, (s) => s.toUpperCase())
    .trim();
}

/**
 * Get metadata for a property key with fallback for unknown keys. Handles both PascalCase (enum
 * names) and camelCase (schema property keys).
 *
 * @param key The property key to look up
 * @param connectorId The connector whose form shows the property, for words that only it uses
 * @returns PropertyMeta with label, description, and category
 */
export function getPropertyMeta(key: string, connectorId?: string): PropertyMeta {
  const meta =
    propertyMetaFor(key, connectorId) ??
    propertyMetaFor(key.charAt(0).toUpperCase() + key.slice(1), connectorId);
  if (meta) return meta;

  return {
    label: formatPropertyName(key),
    description: "",
    category: "General",
  };
}
