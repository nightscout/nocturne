import { RoleAccessLevel, type TenantRoleDto } from "@nocturne/api-client";

const FOLLOWER_READS = [
  "glucose.read",
  "treatments.read",
  "devices.read",
  "therapy.read",
  "alerts.read",
];

/**
 * What the built-in Follower role lets a person see and do, in plain words. Undefined for every
 * other role, and for a Follower role whose permissions were edited so that the words are not
 * true.
 */
export function roleSummary(role: TenantRoleDto): string | undefined {
  const holds = (permission: string) => role.permissions?.includes(permission) ?? false;
  return role.isSystem &&
    role.slug === "follower" &&
    role.accessLevel === RoleAccessLevel.ReadOnly &&
    FOLLOWER_READS.every(holds)
    ? "Can see glucose, insulin, carbs, devices, trackers, alerts and alert rules. Can also see therapy settings, such as basal rates and targets, and the patient record, such as date of birth and weight. Cannot change them. If they acknowledge an alert, it stops for them only."
    : undefined;
}
