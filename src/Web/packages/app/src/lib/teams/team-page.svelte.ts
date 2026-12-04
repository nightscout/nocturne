import { getContext, setContext } from "svelte";
import type { TeamDetail } from "@nocturne/api-client";

/** What an invite link made from a team's page lets its holder do. */
export type InviteKind = "staff" | "manager" | "access";

/** The team a page under `/people/teams/[teamId]` shows, read once by the layout for every tab. */
export interface TeamPage {
  readonly teamId: string;
  /** Set before any tab renders: the layout shows its tabs only once the team has loaded. */
  readonly team: TeamDetail;
  readonly isManager: boolean;
  /**
   * Opens the layout's invite dialog with `kind` chosen. `direct` skips the choice of kind, for a
   * control that already names it.
   */
  openInvite(kind: InviteKind, direct?: boolean): void;
}

const key = "nocturne:teams:team-page";

export function setTeamPage(value: TeamPage): void {
  setContext(key, value);
}

export function teamPage(): TeamPage {
  const value = getContext<TeamPage | undefined>(key);
  if (!value) throw new Error("teamPage() is read only under the team layout.");
  return value;
}
