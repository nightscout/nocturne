/** The staff member can see the person through the team, mirroring TeamPersonStaffState. */
export const PERSON_STAFF_SEES = "sees";

/** The staff member waits for the site's approval, mirroring TeamPersonStaffState. */
export const PERSON_STAFF_WAITS = "waits";

/** The staff member cannot see the person through the team, mirroring TeamPersonStaffState. */
export const PERSON_STAFF_CANNOT = "cannot";

/**
 * Why a staff member cannot see the person, where the team caused it, mirroring
 * TeamPersonStaffReason.
 */
export function personStaffReason(reason: string | null | undefined): string | null {
  if (reason === "not_in_group") return "Not in a group with this person";
  if (reason === "ended") return "Their time on the team ended";
  return null;
}
