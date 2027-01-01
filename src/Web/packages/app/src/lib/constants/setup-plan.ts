import {
  CONNECTOR_SOURCES,
  UPLOADER_SOURCES,
  type ConnectorId,
  type UploaderId,
} from "@nocturne/api-client/data-sources";
import { findSourceFacts } from "./setup-sources.js";

/*
 * The plan that the setup guide of the docs hands to `/setup`. The guide and the app both import
 * the ids and the format from here.
 */

/** Ways to see Nocturne somewhere else. */
export const PLAN_VIEW_IDS = [
  "member-account",
  "school-account",
  "guest-link",
  "public-link",
  "clock",
  "phone-browser",
  "browser-extension",
  "windows-widget",
  "windows-tray",
  "pebble",
  "samsung-tv",
  "alexa",
  "sugarmate",
  "sugarpixel",
  "nightwatch",
  "loopfollow",
] as const;

/** Places that alerts go to. */
export const PLAN_ALERT_IDS = [
  "discord",
  "slack",
  "telegram",
  "whatsapp",
  "email",
  "webhook",
  "sms",
  "imessage",
  "google-chat",
  "ms-teams",
] as const;

export type PlanViewId = (typeof PLAN_VIEW_IDS)[number];
export type PlanAlertId = (typeof PLAN_ALERT_IDS)[number];
export type PlanProductId = ConnectorId | UploaderId | PlanViewId | PlanAlertId;

export const PLAN_PRODUCT_IDS: readonly PlanProductId[] = [
  ...CONNECTOR_SOURCES.map(({ id }) => id),
  ...UPLOADER_SOURCES.map(({ id }) => id),
  ...PLAN_VIEW_IDS,
  ...PLAN_ALERT_IDS,
];

/** Setup has no step for these. */
export const PLAN_IDS_WITHOUT_STEP: ReadonlySet<PlanProductId> = new Set([
  "googlehealth",
  "oura",
  "clock",
  "phone-browser",
  "browser-extension",
  "windows-widget",
  "windows-tray",
  "pebble",
  "samsung-tv",
  "alexa",
  "sugarmate",
  "sugarpixel",
  "nightwatch",
  "loopfollow",
  "sms",
  "imessage",
  "google-chat",
  "ms-teams",
]);

/**
 * Whether setup has a step for a plan, so that a link with it is of use. The plan names no source
 * that another one covers. With Nightscout in it, only the guide moves an app that sends data, and
 * the first run of a site is the only place that connects Nightscout itself.
 */
export function planHasStep(ids: readonly PlanProductId[], siteReady: boolean): boolean {
  const moves = ids.includes("nightscout");
  return ids.some(
    (id) =>
      !PLAN_IDS_WITHOUT_STEP.has(id) &&
      !(moves && findSourceFacts(id)?.role === "app") &&
      !(siteReady && id === "nightscout")
  );
}

const PARAMETER = "plan";
const SEPARATOR = ".";

/** Room for every id, and for ids that a newer guide knows and this app does not. */
export const MAX_PLAN_LENGTH = 1024;

/**
 * The fragment of a link to `/setup`: `#plan=dexcom.loop.discord`. It is a fragment and not a query
 * because a browser does not send it to a server.
 */
export function planFragment(ids: Iterable<PlanProductId>): string {
  return `#${PARAMETER}=${[...new Set(ids)].join(SEPARATOR)}`;
}

/** The members of `values` that are product ids, each once. */
export function knownPlanIds(values: readonly unknown[]): PlanProductId[] {
  return PLAN_PRODUCT_IDS.filter((id) => values.includes(id));
}

/**
 * The ids in a fragment, or null when it holds no plan. Anybody can write the link, so only known
 * ids come out, and a plan that is too long has none.
 */
export function readPlanFragment(hash: string): PlanProductId[] | null {
  const prefix = `#${PARAMETER}=`;
  if (!hash.startsWith(prefix)) return null;
  const text = hash.slice(prefix.length);
  return text.length > MAX_PLAN_LENGTH ? [] : knownPlanIds(text.split(SEPARATOR));
}
