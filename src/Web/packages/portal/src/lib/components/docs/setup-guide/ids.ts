import { INSTALL_STEP_KINDS } from "../install/guide-ids.js";

/*
 * The parts and the kinds of step of a plan. They stand apart from the plan, because the list of
 * events that this site may send has them too, and each page of the site loads that list.
 */

/** Where the guide keeps the times of the parts, for the count only. */
export const TIMES_KEY = "nocturne-docs:setup-guide-times";

export const CHAPTER_IDS = [
  "get-ready",
  "site",
  "side-by-side",
  "first-reading",
  "import",
  "glucose",
  "insulin",
  "server",
  "more-data",
  "followers",
  "alerts",
  "more-alerts",
  "turn-off-nightscout",
] as const;
export type ChapterId = (typeof CHAPTER_IDS)[number];

export const STEP_KINDS = [
  "prepare",
  "sign-up-provider",
  ...INSTALL_STEP_KINDS,
  "open-site",
  "finish-first-run",
  "connect-in-setup",
  "connect-nightscout-in-setup",
  "import-history",
  "compare-days",
  "connect-nightscout",
  "add-connector",
  "enter-account",
  "turn-on-connector",
  "turn-on-cgm-backfill",
  "copy-mylife-history",
  "request-export",
  "import-file",
  "connect-google",
  "add-home-assistant-repository",
  "install-in-home-assistant",
  "connect-home-assistant",
  "check-home-assistant",
  "create-app-token",
  "enter-site-in-app",
  "scan-code",
  "check-active",
  "check-glucose",
  "skip-source-in-setup",
  "enter-meter-value",
  "set-up-on-server",
  "create-read-token",
  "invite-member",
  "hand-over",
  "create-guest-link",
  "turn-on-public-link",
  "make-clock",
  "open-clock",
  "open-on-phone",
  "open-guide",
  "link-chat-account",
  "make-alert-rule",
  "add-channel-without-relay",
  "add-channel",
  "keep-device-alarms",
  "check-nobody-uses-nightscout",
  "check-every-app",
  "check-alerts",
  "turn-off-nightscout-connector",
  "export-nightscout",
  "stop-nightscout",
] as const;
export type StepKind = (typeof STEP_KINDS)[number];
