import {
  ConnectorSyncReason,
  GoogleHealthCategoryKind,
  GoogleHealthFound,
  GoogleHealthSyncPhase,
  GoogleHealthTypeState,
  type GoogleHealthDataTypeStatus,
  type GoogleHealthStatus,
} from "#lib/api/index.js";
import { knownSyncReasonText } from "#lib/connectors/connector-sync-reason.svelte.js";
import { plural } from "#lib/utils/plural.js";
import {
  isGoogleHealthErrorCode,
  type GoogleHealthErrorCode,
} from "#lib/connectors/google-health-error-codes.js";

/** The sentences for the codes a page or request check raises, which no health write ever stores. */
const pageErrorMessages = {
  invalid_configuration: "Check the import start date.",
  preview_required: "Review and save the available data types before importing.",
  no_types_selected: "Select at least one data type before starting an import.",
  disconnect_first: "Disconnect Google Health first.",
  already_running:
    "Another Google Health import is already running. The inventory will be available when it finishes. Refresh this page after that.",
  stored_google_configuration_unreadable:
    "The saved connection cannot be read. Configure it again.",
} satisfies Partial<Record<GoogleHealthErrorCode, string>>;

const pageErrorMessageByCode: ReadonlyMap<string, string> = new Map(
  Object.entries(pageErrorMessages)
);

/**
 * The reason a code travels as in a health write, or null for a code that is only ever a request
 * error.
 */
const codeReasons: Record<GoogleHealthErrorCode, ConnectorSyncReason | null> = {
  configure_first: ConnectorSyncReason.GoogleHealthNotConnected,
  platform_not_configured: ConnectorSyncReason.GoogleHealthNoClient,
  client_changed: ConnectorSyncReason.GoogleHealthClientChanged,
  invalid_configuration: null,
  invalid_callback: ConnectorSyncReason.GoogleHealthInvalidCallback,
  invalid_client_credentials: ConnectorSyncReason.GoogleHealthInvalidClientCredentials,
  oauth_scope_configuration: ConnectorSyncReason.GoogleHealthOauthScopeConfiguration,
  oauth_request_invalid: ConnectorSyncReason.GoogleHealthOauthRequestInvalid,
  invalid_token_response: ConnectorSyncReason.GoogleHealthInvalidTokenResponse,
  preview_required: null,
  no_types_selected: null,
  disconnect_first: null,
  account_mismatch: ConnectorSyncReason.GoogleHealthAccountMismatch,
  expired_signin: ConnectorSyncReason.GoogleHealthExpiredSignin,
  offline_access_required: ConnectorSyncReason.GoogleHealthOfflineAccessRequired,
  partial_consent: ConnectorSyncReason.GoogleHealthPartialConsent,
  permission_denied: ConnectorSyncReason.GoogleHealthPermissionDenied,
  reconnect_required: ConnectorSyncReason.GoogleHealthReconnectRequired,
  rate_limited: ConnectorSyncReason.GoogleHealthRateLimited,
  google_unavailable: ConnectorSyncReason.GoogleHealthGoogleUnavailable,
  already_running: null,
  account_not_linked: ConnectorSyncReason.GoogleHealthAccountNotLinked,
  invalid_google_request: ConnectorSyncReason.GoogleHealthInvalidGoogleRequest,
  preview_access_denied: ConnectorSyncReason.GoogleHealthPreviewAccessDenied,
  google_resource_not_found: ConnectorSyncReason.GoogleHealthGoogleResourceNotFound,
  data_access_denied: ConnectorSyncReason.GoogleHealthDataAccessDenied,
  invalid_time_range: ConnectorSyncReason.GoogleHealthInvalidTimeRange,
  invalid_filter_operator: ConnectorSyncReason.GoogleHealthInvalidFilterOperator,
  invalid_google_filter: ConnectorSyncReason.GoogleHealthInvalidGoogleFilter,
  invalid_google_data_type: ConnectorSyncReason.GoogleHealthInvalidGoogleDataType,
  invalid_source_family: ConnectorSyncReason.GoogleHealthInvalidSourceFamily,
  invalid_google_response: ConnectorSyncReason.GoogleHealthInvalidGoogleResponse,
  stored_google_configuration_unreadable: null,
  unsupported_type: ConnectorSyncReason.GoogleHealthUnsupportedType,
  revoke_in_google: ConnectorSyncReason.GoogleHealthRevokeInGoogle,
  history_too_large: ConnectorSyncReason.GoogleHealthHistoryTooLarge,
  invalid_google_data: ConnectorSyncReason.GoogleHealthInvalidGoogleData,
  pagination_failed: ConnectorSyncReason.GoogleHealthPaginationFailed,
  internal_sync: ConnectorSyncReason.GoogleHealthInternalSync,
  internal_sync_native_write: ConnectorSyncReason.GoogleHealthInternalSyncNativeWrite,
  activation_failed: ConnectorSyncReason.GoogleHealthActivationFailed,
};

/** The sentence for a server error code, or a generic one for a code this page does not know. */
export function errorMessage(code: string): string {
  return knownErrorMessage(code) ?? "The import could not be completed.";
}

export function knownErrorMessage(code: string): string | undefined {
  if (!isGoogleHealthErrorCode(code)) return undefined;
  const pageMessage = pageErrorMessageByCode.get(code);
  if (pageMessage !== undefined) return pageMessage;
  return knownSyncReasonText(codeReasons[code]);
}

const notices = {
  importRunning:
    "The import is running in the background. You can leave this page and return later.",
  importCompleted: "Google Health import completed.",
  settingsSaved:
    "Import settings saved. No import has started. Automatic sync picks up the selection on its next scheduled run.",
  settingsSavedPaused:
    "Import settings saved. No import has started. Imports resume when your Nocturne operator turns Google Health back on.",
  settingsSavedOnly: "Import settings saved.",
  selectionPaused:
    "Import settings saved. Imports are paused because no data types are selected. Previously imported data is kept.",
  statusUnavailable: "Import status is temporarily unavailable. Retrying.",
  disconnected: "Google Health is disconnected. Nocturne kept your imported data.",
  alreadyRunning: pageErrorMessages.already_running,
};

export type NoticeKey = keyof typeof notices;

export function noticeText(key: NoticeKey): string {
  return notices[key];
}

/** What a new import covers while no start date is set. */
export function lookbackSentence(days: number | undefined): string {
  return days
    ? plural(days, [
        "While the field is empty, a new import covers the last # day.",
        "While the field is empty, a new import covers the last # days.",
      ])
    : "While the field is empty, a new import covers the configured history lookback.";
}

const connectionOutcomes: Record<string, string> = {
  failed: "Google sign-in failed or was canceled.",
  provider_denied: "Google did not grant the requested read access.",
  no_session:
    "The Nocturne session was missing after the Google redirect. Sign in and reconnect in the same browser.",
};

/** Why the sign-in redirect came back without connecting, or undefined for any other value. */
export function connectionOutcome(outcome: string): string | undefined {
  return Object.hasOwn(connectionOutcomes, outcome)
    ? connectionOutcomes[outcome]
    : knownErrorMessage(outcome);
}

const categoryLabels: Record<GoogleHealthCategoryKind, string> = {
  [GoogleHealthCategoryKind.Vitals]: "Vitals",
  [GoogleHealthCategoryKind.Activity]: "Activity",
  [GoogleHealthCategoryKind.BodyMeasurement]: "Body measurement",
  [GoogleHealthCategoryKind.Nutrition]: "Nutrition",
  [GoogleHealthCategoryKind.Sleep]: "Sleep",
  [GoogleHealthCategoryKind.CycleTracking]: "Cycle tracking",
};

const dataTypeLabels: Record<string, string> = {
  steps: "Steps",
  heartrate: "Heart rate",
  weight: "Weight",
  sleep: "Sleep sessions and stages",
  activeenergyburned: "Active energy burned",
  totalcalories: "Total calories",
  distance: "Distance",
  floors: "Floors",
  exercise: "Workouts",
  bodyfat: "Body fat",
  height: "Height",
  nutritionlog: "Meals and nutrition",
  hydrationlog: "Fluid intake",
  bloodglucose: "Blood glucose",
  oxygensaturation: "Oxygen saturation",
  heartratevariability: "Heart rate variability",
  dailyrestingheartrate: "Resting heart rate",
  dailyoxygensaturation: "Daily oxygen saturation",
  dailyrespiratoryrate: "Daily respiratory rate",
  respiratoryratesleepsummary: "Sleep respiratory rate",
  corebodytemperature: "Core body temperature",
  menstrualperiod: "Menstrual period",
  ovulationtest: "Ovulation test",
  cervicalmucus: "Cervical mucus",
  sexualactivity: "Sexual activity",
};

export function categoryLabel(kind: GoogleHealthCategoryKind): string {
  return categoryLabels[kind];
}

// Dashes stripped so no key reads as a translatable message to Wuchale.
export function dataTypeLabel(type: string | null | undefined): string {
  return dataTypeLabels[(type ?? "").replaceAll("-", "")] ?? "Unknown data type";
}

const destinationLabels: Record<string, string> = {
  stepcounts: "Step history",
  heartrates: "Heart-rate history",
  bodyweights: "Weight history",
  sleepsessions: "Sleep history",
  meals: "Meals",
  fluidintakes: "Fluid intake history",
};

export function destinationLabel(destination: string | null | undefined): string {
  return destination
    ? (destinationLabels[destination.replaceAll("-", "")] ?? destination)
    : "No destination yet";
}

export function typeStateLabel(type: GoogleHealthDataTypeStatus): string {
  switch (type.state) {
    case GoogleHealthTypeState.ReadFailed:
      return `Read failed (${type.errorCode})`;
    case GoogleHealthTypeState.NoReadonlyScope:
      return "Google Health currently provides no read-only scope for this type.";
    case GoogleHealthTypeState.NotReadable:
      return "Not exposed as a readable Google Health API data type.";
    case GoogleHealthTypeState.NotYetSupported:
      return "Not yet supported by Nocturne";
    case GoogleHealthTypeState.PermissionNotGranted:
      return "Permission not granted";
    case GoogleHealthTypeState.NeedsAttention:
      return "Import needs attention";
    case GoogleHealthTypeState.Importing:
      return "Import enabled";
    case GoogleHealthTypeState.ImportingNoData:
      return "Import enabled. No data found.";
    case GoogleHealthTypeState.Available:
      return "Available to connect";
    case GoogleHealthTypeState.AvailableNoData:
      return "Supported, but no data found";
    default:
      return "Not scanned";
  }
}

export function foundLabel(type: GoogleHealthDataTypeStatus): string {
  switch (type.found) {
    case GoogleHealthFound.NoPermission:
      return "No permission";
    case GoogleHealthFound.ScanFailed:
      return "Scan failed";
    case GoogleHealthFound.Found:
      return `Yes (${type.count})`;
    case GoogleHealthFound.None:
      return "No";
    default:
      return "Not scanned";
  }
}

export function syncPhaseLabel(status: GoogleHealthStatus): string {
  switch (status.syncPhase) {
    case GoogleHealthSyncPhase.Queued:
      return "Waiting for the background worker";
    case GoogleHealthSyncPhase.RefreshingSession:
      return "Refreshing the Google session";
    case GoogleHealthSyncPhase.Reading:
      return status.syncDataType
        ? `Reading ${dataTypeLabel(status.syncDataType)}`
        : "Reading Google Health data";
    case GoogleHealthSyncPhase.Validating:
      return "Validating the downloaded data";
    case GoogleHealthSyncPhase.Integrating:
      return "Updating Nocturne health records";
    default:
      return "Preparing the import";
  }
}
