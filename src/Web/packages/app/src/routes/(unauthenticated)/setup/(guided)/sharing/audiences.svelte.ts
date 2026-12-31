import HeartHandshake from "@lucide/svelte/icons/heart-handshake";
import School from "@lucide/svelte/icons/school";
import Stethoscope from "@lucide/svelte/icons/stethoscope";
import Globe from "@lucide/svelte/icons/globe";
import UserRound from "@lucide/svelte/icons/user-round";
import type { Component } from "svelte";
import { RoleAccessLevel, type TenantRoleDto } from "#lib/api/index.js";
import type { InviteRoleChoice } from "#lib/components/members/CreateInviteCard.svelte";
import { OWN_DEVICE_PERMISSIONS } from "#lib/components/members/role-summary.svelte.js";
import type { PatientVoice } from "#lib/onboarding/patient-voice.svelte.js";

export type SharingAudienceId = "family" | "school" | "temporary" | "public" | "just-me";

/** One answer to "who else should see it", each opening an existing sharing flow. */
export interface SharingAudience {
  id: SharingAudienceId;
  icon: Component;
  title: string;
  description: string;
  /** Choosing it clears every other choice, and choosing another clears it. */
  exclusive?: boolean;
}

export function sharingQuestion(voice: PatientVoice): string {
  return voice.kind === "self"
    ? "Who else can see your data?"
    : voice.kind === "named"
      ? `Who else can see ${voice.name}'s data?`
      : "Who else can see this data?";
}

/** Built per call, so the copy is translated in the locale current at the call. */
export function sharingAudiences(voice: PatientVoice): SharingAudience[] {
  return [
    {
      id: "family",
      icon: HeartHandshake,
      title: "Family or carers",
      description:
        voice.kind === "self"
          ? "People who help look after you. Each signs in with their own account, and you choose what they can do."
          : voice.kind === "named"
            ? `People who help look after ${voice.name}. Each signs in with their own account, and you choose what they can do.`
            : "People who help with day-to-day care. Each signs in with their own account, and you choose what they can do.",
    },
    {
      id: "school",
      icon: School,
      title: "A school or a teacher",
      description:
        voice.kind === "self"
          ? "People at school who need to see your data all the time. Each signs in with their own account, and they cannot change anything."
          : voice.kind === "named"
            ? `People at school who need to see ${voice.name}'s data all the time. Each signs in with their own account, and they cannot change anything.`
            : "People at school who need to see the data all the time. Each signs in with their own account, and they cannot change anything.",
    },
    {
      id: "temporary",
      icon: Stethoscope,
      title: "A clinic visit or another short visit",
      description:
        voice.kind === "self"
          ? "A code that lets a doctor or nurse see your data without an account. It cannot change anything. It works one time, and the access stops 48 hours after you make the code."
          : voice.kind === "named"
            ? `A code that lets a doctor or nurse see ${voice.name}'s data without an account. It cannot change anything. It works one time, and the access stops 48 hours after you make the code.`
            : "A code that lets a doctor or nurse see the data without an account. It cannot change anything. It works one time, and the access stops 48 hours after you make the code.",
    },
    {
      id: "public",
      icon: Globe,
      title: "Anyone with a link",
      description:
        "A read-only page that anyone with the link can open. It stays off until you turn it on, and shows only the last 24 hours unless you choose more.",
    },
    {
      id: "just-me",
      icon: UserRound,
      title: "Just me for now",
      description:
        voice.kind === "self"
          ? "Keep your data to yourself. You can share it later from Settings."
          : voice.kind === "named"
            ? `Keep ${voice.name}'s data to yourself for now. You can share it later from Settings.`
            : "Keep this data to yourself for now. You can share it later from Settings.",
      exclusive: true,
    },
  ];
}

/**
 * The seeded roles a family member or carer is offered, in plain words, matched by slug. Each is
 * offered only while the server judges its permissions to be at the level its words promise, since
 * a seeded role's permissions can be edited.
 */
export function familyRoleChoices(roles: TenantRoleDto[]): InviteRoleChoice[] {
  const levels: (Omit<InviteRoleChoice, "roleId"> & { slug: string; level: RoleAccessLevel })[] = [
    {
      slug: "clinician",
      level: RoleAccessLevel.ReadOnly,
      label: "Can see everything",
      description: "Readings, treatments, devices and reports. They cannot change anything.",
    },
    {
      slug: "caretaker",
      level: RoleAccessLevel.ReadAndLogTreatments,
      label: "Can see and log treatments",
      description: "They can also log insulin and carbs, change alerts, and set up data sources.",
    },
    {
      slug: "admin",
      level: RoleAccessLevel.Manage,
      label: "Can manage settings",
      description:
        "They can also change settings, therapy settings included, edit or delete readings and device data, manage roles, and choose who else has access.",
    },
  ];

  return levels.flatMap(({ slug, level, label, description }) => {
    const role = roles.find((r) => r.slug === slug);
    return role?.id && role.accessLevel === level ? [{ roleId: role.id, label, description }] : [];
  });
}

/** What the words of {@link schoolRoleChoices} name. */
const VIEWER_READS = ["glucose.read", "reports.read"];

/**
 * The seeded viewer role, for a person at school who looks and changes nothing. It is offered only
 * while its permissions are the ones its words name, since they can be edited.
 */
export function schoolRoleChoices(roles: TenantRoleDto[]): InviteRoleChoice[] {
  const viewer = roles.find((r) => r.slug === "viewer");
  const permissions = viewer?.permissions ?? [];
  return viewer?.id &&
    VIEWER_READS.every((p) => permissions.includes(p)) &&
    permissions.every((p) => VIEWER_READS.includes(p) || OWN_DEVICE_PERMISSIONS.includes(p))
    ? [
        {
          roleId: viewer.id,
          label: "Can see glucose and reports",
          description:
            "Glucose readings and the Reports section. They do not see alerts and cannot change anything.",
        },
      ]
    : [];
}

/** The owner role, the one thing a helper's invite grants: the person they hand Nocturne over to. */
export function handoverRoleChoices(roles: TenantRoleDto[]): InviteRoleChoice[] {
  const owner = roles.find((r) => r.slug === "owner");
  return owner?.id
    ? [{ roleId: owner.id, label: "Owner", description: "They own Nocturne, the same as you." }]
    : [];
}
