import { a1cLabel } from "#lib/utils/a1c-formatting.js";
import type { DataCategoryScope } from "#lib/components/members/data-categories.js";
import type { OAuthScope, PermissionAtom } from "@nocturne/api-client";

export type Scope = `${OAuthScope}` | `${PermissionAtom}`;

export type ScopeCategoryGroup =
  | "record"
  | "therapy"
  | "account"
  | "administration"
  | "audit"
  | "oauth";

/**
 * A category groups the scopes one row of a permission picker or summary grants. `read` and
 * `readwrite` are the two levels of a data category, `full` the single scope of a toggle.
 * `alsoGrants` lists scopes that holding `full` implies. The `oauth` group is scopes that only
 * OAuth clients and tokens hold, never a role.
 */
export interface ScopeCategory {
  label: string;
  description: string;
  group: ScopeCategoryGroup;
  read?: Scope;
  readwrite?: Scope;
  full?: Scope;
  alsoGrants?: Scope[];
}

/** Built per call, as `reportCategories` is. */
export function scopeLabels(): Record<Scope, string> {
  return {
    "glucose.read": "View glucose readings",
    "glucose.readwrite": "View, record and remove glucose readings",
    "treatments.read": "View treatments",
    "treatments.readwrite": "View, record and remove treatments",
    "devices.read": "View device status",
    "devices.readwrite": "View, update and remove device status",
    "therapy.read": "View therapy settings",
    "therapy.readwrite": "View, update and remove therapy settings",
    "settings.admin": "View the list of all Nightscout settings, including app pairing keys",
    "alerts.read": "View alerts",
    "alerts.readwrite": "Manage alerts",
    "alerts.acknowledge": "Silence an alarm for all members for a time",
    "reports.read": "View reports and analytics",
    "goals.write": "Propose goals. Only an owner can set, accept, decline or retire a goal",
    "identity.read": "View your email address and linked accounts",
    "sharing.readwrite": "Manage sharing settings",
    "heartrate.read": "View heart rate data",
    "heartrate.readwrite": "View, record and remove heart rate data",
    "stepcount.read": "View step count data",
    "stepcount.readwrite": "View, record and remove step count data",
    "sleep.read": "View sleep data",
    "sleep.readwrite": "View, record and remove sleep data",
    "food.read": "View food data",
    "food.readwrite": "View, record and remove food data",
    "connectors.read": "View which data sources are connected and whether they are syncing",
    "connectors.readwrite":
      "Connect, change and remove data sources. Data from a connected source is added to your record",
    "health.read": "View all health data (read-only)",
    "health.readwrite": "View, update and remove all health data",
    "device.notify": "Send notifications to this device, and mute an alert for yourself from it",
    "device.actuate":
      "Use this device's alarms: sound, vibration, flashlight, and full-screen alerts",
    "notifications.send":
      "Show you notices in your notifications. If you are an owner or an administrator, also show them to the owners or to all members",
    "roles.manage": "Create, edit and delete roles",
    "members.invite": "Create and send invite links",
    "members.manage": "Edit member roles and remove members",
    "tenant.settings": "Change site name, units and preferences",
    "sharing.manage": "Manage public sharing and followers",
    "sharing.guest": "Create and revoke temporary guest access links",
    "audit.read": "Read the history of data changes",
    "audit.manage": "Configure audit retention and export",
    "*": "Full access to all data and settings, including deletion",
  };
}

/** The name of the data a read scope covers. Built per call, as `scopeLabels` is. */
export function readScopeName(scope: DataCategoryScope): string {
  const names: Record<DataCategoryScope, string> = {
    "glucose.read": "Blood glucose",
    "treatments.read": "Treatments",
    "devices.read": "Device status",
    "therapy.read": "Therapy settings",
    "alerts.read": "Alerts",
    "heartrate.read": "Heart rate",
    "stepcount.read": "Step count",
    "sleep.read": "Sleep",
    "food.read": "Food & meals",
    "reports.read": "Reports",
  };
  return names[scope];
}

export function scopeCategories(): ScopeCategory[] {
  const labels = scopeLabels();
  return [
    {
      label: readScopeName("glucose.read"),
      description: "CGM readings and manual blood glucose entries",
      group: "record",
      read: "glucose.read",
      readwrite: "glucose.readwrite",
    },
    {
      label: readScopeName("treatments.read"),
      description: "Insulin doses, carb entries, and therapy events",
      group: "record",
      read: "treatments.read",
      readwrite: "treatments.readwrite",
    },
    {
      label: readScopeName("devices.read"),
      description: "Pump, CGM, and phone status reports",
      group: "record",
      read: "devices.read",
      readwrite: "devices.readwrite",
    },
    {
      label: readScopeName("heartrate.read"),
      description: "Heart rate data from wearables",
      group: "record",
      read: "heartrate.read",
      readwrite: "heartrate.readwrite",
    },
    {
      label: readScopeName("stepcount.read"),
      description: "Daily step counts from activity trackers",
      group: "record",
      read: "stepcount.read",
      readwrite: "stepcount.readwrite",
    },
    {
      label: readScopeName("sleep.read"),
      description: "Sleep sessions, stages, and overnight biometrics",
      group: "record",
      read: "sleep.read",
      readwrite: "sleep.readwrite",
    },
    {
      label: readScopeName("food.read"),
      description: "Food database entries and nutritional information",
      group: "record",
      read: "food.read",
      readwrite: "food.readwrite",
    },
    {
      label: "Data sources",
      description: "Apps and services that send data to your record",
      group: "record",
      read: "connectors.read",
      readwrite: "connectors.readwrite",
    },
    {
      label: readScopeName("reports.read"),
      description: `Generated reports and data exports, and statistics: time in range, ${a1cLabel(true)} estimates, and averages`,
      group: "record",
      read: "reports.read",
    },
    {
      label: "Propose goals",
      description: labels["goals.write"],
      group: "record",
      full: "goals.write",
    },
    {
      label: readScopeName("therapy.read"),
      description: "Basal rates, sensitivity factors, carb ratios, and targets",
      group: "therapy",
      read: "therapy.read",
      readwrite: "therapy.readwrite",
    },
    {
      label: "Nightscout settings",
      description: labels["settings.admin"],
      group: "therapy",
      full: "settings.admin",
    },
    {
      label: readScopeName("alerts.read"),
      description: "Alert rules, notification delivery, and history",
      group: "therapy",
      read: "alerts.read",
      readwrite: "alerts.readwrite",
    },
    {
      label: "Silence alarms",
      description: labels["alerts.acknowledge"],
      group: "therapy",
      full: "alerts.acknowledge",
    },
    {
      label: "Identity",
      description: "Email address and linked accounts",
      group: "account",
      read: "identity.read",
    },
    {
      label: "Manage roles",
      description: labels["roles.manage"],
      group: "administration",
      full: "roles.manage",
    },
    {
      label: "Invite members",
      description: labels["members.invite"],
      group: "administration",
      full: "members.invite",
    },
    {
      label: "Manage members",
      description: labels["members.manage"],
      group: "administration",
      full: "members.manage",
    },
    {
      label: "Site settings",
      description: labels["tenant.settings"],
      group: "administration",
      full: "tenant.settings",
    },
    {
      label: "Manage sharing",
      description: labels["sharing.manage"],
      group: "administration",
      full: "sharing.manage",
    },
    {
      label: "Guest links",
      description: labels["sharing.guest"],
      group: "administration",
      full: "sharing.guest",
    },
    {
      label: "View audit logs",
      description: labels["audit.read"],
      group: "audit",
      full: "audit.read",
    },
    {
      label: "Manage audit settings",
      description: labels["audit.manage"],
      group: "audit",
      full: "audit.manage",
      alsoGrants: ["audit.read"],
    },
    {
      label: "All health data",
      description: "Covers all the health categories",
      group: "oauth",
      read: "health.read",
      readwrite: "health.readwrite",
    },
    {
      label: "Sharing",
      description: labels["sharing.readwrite"],
      group: "oauth",
      full: "sharing.readwrite",
    },
    {
      label: "All permissions",
      description: labels["*"],
      group: "oauth",
      full: "*",
    },
  ];
}
