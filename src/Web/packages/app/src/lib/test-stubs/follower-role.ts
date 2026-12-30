import { RoleAccessLevel, type TenantRoleDto } from "@nocturne/api-client";

/** The built-in Follower role as `GET /roles` serves it to someone who may give it. */
export const followerRole: TenantRoleDto = {
  id: "66666666-6666-6666-6666-666666666666",
  name: "Follower",
  slug: "follower",
  isSystem: true,
  permissions: [
    "glucose.read",
    "treatments.read",
    "devices.read",
    "therapy.read",
    "alerts.read",
    "device.notify",
    "device.actuate",
  ],
  accessLevel: RoleAccessLevel.ReadOnly,
  canGrant: true,
};

/** What the words about the role name, wherever it can be given. */
export const followerWords =
  /cannot change them:.*date of diagnosis.*AAPS shares with paired phones.*last remote command.*size of a bolus.*it stops for them only/;
