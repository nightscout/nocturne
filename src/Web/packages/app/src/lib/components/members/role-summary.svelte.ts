import { RoleAccessLevel, type TenantRoleDto } from "@nocturne/api-client";

const FOLLOWER_READS = [
  "glucose.read",
  "treatments.read",
  "devices.read",
  "therapy.read",
  "alerts.read",
];

/** What the words need not name: control of the person's own phones. */
export const OWN_DEVICE_PERMISSIONS = ["device.notify", "device.actuate"];

export interface RoleSummaryWords {
  lead: string;
  sees: string[];
  alerts: string;
  /** Permissions that an edit gave the role, which the words do not name. */
  others: string[];
}

/**
 * What the Follower role lets a person see and do, in plain words. Undefined for every other role,
 * and for a Follower role whose permissions were edited so that the words are not true.
 */
export function roleSummary(
  role: Pick<TenantRoleDto, "slug" | "permissions" | "accessLevel">
): RoleSummaryWords | undefined {
  const holds = (permission: string) => role.permissions?.includes(permission) ?? false;
  if (
    role.slug !== "follower" ||
    role.accessLevel !== RoleAccessLevel.ReadOnly ||
    !FOLLOWER_READS.every(holds)
  ) {
    return undefined;
  }

  return {
    lead: "With this role, a person can see all of these items, but cannot change them:",
    sees: [
      "Glucose, insulin, carbs, notes, and activities",
      "Devices, body sites, trackers, alerts, and alert rules",
      "Therapy settings, such as basal rates, carb ratios, and targets",
      "The full patient record: name, picture, pronouns, sex, date of birth, type of diabetes, date of diagnosis, and time zone",
      "Body weight and body fat, and the time zone history, which can show travel",
      "The settings that AAPS shares with paired phones, and the pairing keys of those phones",
      "The last remote command of each type that was sent to AAPS, and its answer. This can show the size of a bolus.",
      "The remote commands that the phone with the pump app accepts, and their limits",
    ],
    alerts: "If they acknowledge an alert, it stops for them only.",
    others: (role.permissions ?? []).filter(
      (p) => !FOLLOWER_READS.includes(p) && !OWN_DEVICE_PERMISSIONS.includes(p)
    ),
  };
}
