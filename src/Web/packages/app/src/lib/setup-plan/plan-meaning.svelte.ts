import {
  CONNECTOR_SOURCES,
  UPLOADER_SOURCES,
  type ConnectorId,
  type UploaderId,
} from "@nocturne/api-client/data-sources";
import {
  PLAN_PRODUCT_IDS,
  type PlanAlertId,
  type PlanProductId,
  type PlanViewId,
} from "#lib/constants/setup-plan.js";
import type { SharingAudienceId } from "#routes/(unauthenticated)/setup/(guided)/sharing/audiences.svelte.js";

/**
 * What a product of a plan stands for in setup.
 *
 * - `migration`: the Nightscout path of the first-run setup.
 * - `source`: a connector or an app in the list of data sources.
 * - `audience`: an answer to who else can see the data.
 * - `alert`: a place that alerts can go to.
 * - `later`: setup has no choice for it.
 */
export type PlanMeaning =
  | { readonly kind: "migration" | "source" | "alert" | "later" }
  | { readonly kind: "audience"; readonly audience: SharingAudienceId };

const SOURCE = { kind: "source" } as const;
const ALERT = { kind: "alert" } as const;
const LATER = { kind: "later" } as const;
const audience = (id: SharingAudienceId) => ({ kind: "audience", audience: id }) as const;

export const PLAN_MEANING: Readonly<Record<PlanProductId, PlanMeaning>> = {
  nightscout: { kind: "migration" },

  dexcom: SOURCE,
  librelinkup: SOURCE,
  eversense: SOURCE,
  carelink: SOURCE,
  tandem: SOURCE,
  twiist: SOURCE,
  glooko: SOURCE,
  mylife: SOURCE,
  tidepool: SOURCE,
  gluroo: SOURCE,
  nocturneremote: SOURCE,
  myfitnesspal: SOURCE,
  homeassistant: SOURCE,
  googlehealth: LATER,
  oura: LATER,

  loop: SOURCE,
  aaps: SOURCE,
  trio: SOURCE,
  iaps: SOURCE,
  rockit: SOURCE,
  xdrip: SOURCE,
  xdrip4ios: SOURCE,
  zukka: SOURCE,
  juggluco: SOURCE,
  spike: SOURCE,
  glucotracker: SOURCE,
  "nightscout-uploader": SOURCE,
  prelude: SOURCE,

  "member-account": audience("family"),
  "school-account": audience("school"),
  "guest-link": audience("temporary"),
  "public-link": audience("public"),
  clock: LATER,
  "phone-browser": LATER,
  "browser-extension": LATER,
  "windows-widget": LATER,
  "windows-tray": LATER,
  pebble: LATER,
  "samsung-tv": LATER,
  alexa: LATER,
  sugarmate: LATER,
  sugarpixel: LATER,
  nightwatch: LATER,
  loopfollow: LATER,

  discord: ALERT,
  slack: ALERT,
  telegram: ALERT,
  whatsapp: ALERT,
  email: ALERT,
  webhook: ALERT,
  sms: LATER,
  imessage: LATER,
  "google-chat": LATER,
  "ms-teams": LATER,
};

/** The part of setup a plan is asked about in: the first run, or the list that follows it. */
export type PlanStage = "core" | "hub";

const SOURCE_NAMES: ReadonlyMap<string, string> = new Map(
  [...CONNECTOR_SOURCES, ...UPLOADER_SOURCES].map(({ id, name }) => [id, name])
);

function ownName(id: PlanViewId | PlanAlertId): string {
  switch (id) {
    case "member-account":
      return "An account for another person";
    case "school-account":
      return "An account for a person at school or childcare";
    case "guest-link":
      return "A guest link";
    case "public-link":
      return "A public link";
    case "clock":
      return "A clock";
    case "phone-browser":
      return "Nocturne in the browser of a phone";
    case "browser-extension":
      return "The browser extension";
    case "windows-widget":
      return "The Windows widget";
    case "windows-tray":
      return "The Windows tray app";
    case "pebble":
      return "The Pebble watchface";
    case "samsung-tv":
      return "The Samsung TV app";
    case "email":
      return "Email";
    case "webhook":
      return "A webhook";
    case "sms":
      return "Text message";
    case "alexa":
      // @wc-ignore
      return "Alexa";
    case "sugarmate":
      // @wc-ignore
      return "Sugarmate";
    case "sugarpixel":
      // @wc-ignore
      return "SugarPixel";
    case "nightwatch":
      // @wc-ignore
      return "Nightwatch";
    case "loopfollow":
      // @wc-ignore
      return "LoopFollow";
    case "discord":
      // @wc-ignore
      return "Discord";
    case "slack":
      // @wc-ignore
      return "Slack";
    case "telegram":
      // @wc-ignore
      return "Telegram";
    case "whatsapp":
      // @wc-ignore
      return "WhatsApp";
    case "imessage":
      // @wc-ignore
      return "iMessage";
    case "google-chat":
      // @wc-ignore
      return "Google Chat";
    case "ms-teams":
      // @wc-ignore
      return "MS Teams";
  }
}

const isSource = (id: PlanProductId): id is ConnectorId | UploaderId => SOURCE_NAMES.has(id);

/** The app's own name for a product. Nothing of the link is shown. */
export function planProductName(id: PlanProductId): string {
  return isSource(id) ? (SOURCE_NAMES.get(id) ?? id) : ownName(id);
}

/** The products of `plan` that stand for `kind`, in the order of the list and not of the link. */
export function plannedProducts(
  plan: ReadonlySet<PlanProductId>,
  kind: PlanMeaning["kind"]
): PlanProductId[] {
  return PLAN_PRODUCT_IDS.filter((id) => plan.has(id) && PLAN_MEANING[id].kind === kind);
}

export function plannedAudiences(plan: ReadonlySet<PlanProductId>): SharingAudienceId[] {
  return plannedProducts(plan, "audience").flatMap((id) => {
    const meaning = PLAN_MEANING[id];
    return meaning.kind === "audience" ? [meaning.audience] : [];
  });
}
