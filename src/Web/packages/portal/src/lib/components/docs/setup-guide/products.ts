import type { ResolvedPathname } from "$app/types";
import {
  CONNECTOR_SOURCES,
  UPLOADER_SOURCES,
  type ConnectorId,
  type UploaderId,
} from "@nocturne/api-client/data-sources";
import { sourceFacts, type DataKind, type SourceRole } from "@nocturne/app/constants/setup-sources";
import type { PlanAlertId, PlanProductId, PlanViewId } from "@nocturne/app/constants/setup-plan";
import type { StepKind } from "./ids.js";
import { ownName } from "./text.svelte.js";
import type { AlgorithmId, OwnAutomation, PumpId, SensorId } from "./matrix.js";

/**
 * - `supported`: Nocturne has the way, and a guide or a setup screen for it.
 * - `limited`: the same, with the limits in `limits`.
 * - `ending`: it works today, and the service behind it ends.
 * - `not-yet`: no way today, or none that the docs describe.
 */
export type Support = "supported" | "limited" | "ending" | "not-yet";

/** Seen from Nocturne. */
export type Direction = "in" | "out" | "both";

export type { DataKind };

/** `alert` is a place that alerts and answers go to. */
export type Role = SourceRole | "alert";

export type NeedId =
  | "dexcom-share"
  | "librelinkup-follower"
  | "eversense-follower"
  | "carelink-account"
  | "tandem-account"
  | "twiist-follower"
  | "glooko-account"
  | "tidepool-account"
  | "gluroo-secret"
  | "nightscout-secret"
  | "app-shows-glucose"
  | "other-nocturne-token"
  | "myfitnesspal-account"
  | "google-account"
  | "oura-export"
  | "home-assistant"
  | "amazon-developer"
  | "webhook-receiver"
  | "chat-account"
  | "server-turned-on"
  | "provider-account"
  | "own-device";

export type LimitId =
  | "late-data"
  | "no-reservoir"
  | "file-import"
  | "trio-old-records"
  | "store-listing-pending"
  | "tv-store-pending"
  | "service-ends"
  | "no-glucose-alerts"
  | "message-window";

export type { StepKind };

export type CheckedOn = `${number}-${number}-${number}`;

export interface Product {
  readonly id: string;
  readonly name: string;
  /** More words that a person types for it. The name is searched too. */
  readonly searchTerms: readonly string[];
  /** Where it runs. Empty for an account or a service. */
  readonly platforms: readonly string[];
  readonly role: Role;
  readonly direction: Direction;
  /** Which of glucose, insulin and carbs it brings to Nocturne. */
  readonly carries: readonly DataKind[];
  /** Its data comes in batches, hours late. */
  readonly late: boolean;
  /** What a person must have before the first step. */
  readonly needs: readonly NeedId[];
  readonly steps: readonly StepKind[];
  readonly limits: readonly LimitId[];
  readonly links: readonly (ResolvedPathname | `https://${string}`)[];
  readonly support: Support;
  /** The product to use in its place. */
  readonly leadsTo?: ProductId;
  /** The owner of a self-hosted server must set it up before anybody can use it. */
  readonly ownerSetsUp?: true;
  /** Nocturne Relay can carry it, so a server does not need a bot of its own for it. */
  readonly relay?: true;
  /** The day a person compared the entry with the code and the docs. */
  readonly lastChecked: CheckedOn;
}

type Facts = Omit<
  Product,
  "id" | "name" | "platforms" | "carries" | "late" | "limits" | "needs" | "direction" | "role"
> &
  Partial<Pick<Product, "limits" | "needs" | "direction" | "role">>;

const CHECKED: CheckedOn = "2026-12-29";

const CONNECT = ["add-connector", "enter-account", "turn-on-connector", "check-active"] as const;
const SEND = ["create-app-token", "enter-site-in-app", "check-active"] as const;
const SCAN = ["scan-code", "check-active"] as const;
const READ = ["create-read-token", "enter-site-in-app"] as const;
const KEYS = "/docs/connecting-apps/aid-app-keys";
const START = "/docs/getting-started";

const CONNECTORS = {
  dexcom: {
    searchTerms: ["Share", "Clarity", "G6", "G7"],
    needs: ["dexcom-share"],
    steps: CONNECT,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  librelinkup: {
    searchTerms: ["LibreLinkUp", "LibreView", "FSL", "Abbott"],
    needs: ["librelinkup-follower"],
    steps: CONNECT,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  eversense: {
    searchTerms: ["Eversense NOW", "Senseonics"],
    needs: ["eversense-follower"],
    steps: CONNECT,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  carelink: {
    searchTerms: ["MiniMed"],
    needs: ["carelink-account"],
    steps: CONNECT,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  tandem: {
    searchTerms: ["t:connect", "TConnect"],
    needs: ["tandem-account"],
    steps: CONNECT,
    limits: ["late-data"],
    links: [START],
    support: "limited",
    lastChecked: CHECKED,
  },
  twiist: {
    searchTerms: ["twiist insiight", "Sequel"],
    needs: ["twiist-follower"],
    steps: CONNECT,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  glooko: {
    searchTerms: ["Diasend", "CamAPS FX", "YpsoPump", "Omnipod"],
    needs: ["glooko-account"],
    steps: CONNECT,
    limits: ["late-data", "no-reservoir"],
    links: [START],
    support: "limited",
    lastChecked: CHECKED,
  },
  mylife: {
    searchTerms: ["MyLife Cloud", "Ypsomed"],
    steps: ["copy-mylife-history"],
    limits: ["service-ends"],
    links: [],
    support: "ending",
    lastChecked: CHECKED,
  },
  tidepool: {
    searchTerms: [],
    needs: ["tidepool-account"],
    steps: CONNECT,
    limits: ["late-data"],
    links: [START],
    support: "limited",
    lastChecked: CHECKED,
  },
  gluroo: {
    searchTerms: ["Global Connect"],
    needs: ["gluroo-secret"],
    steps: CONNECT,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  nightscout: {
    searchTerms: ["NS", "cgm-remote-monitor"],
    needs: ["nightscout-secret"],
    steps: CONNECT,
    links: ["/docs/migrating-from-nightscout"],
    support: "supported",
    direction: "both",
    lastChecked: CHECKED,
  },
  nocturneremote: {
    searchTerms: ["Nocturne"],
    needs: ["other-nocturne-token"],
    steps: ["create-read-token", ...CONNECT],
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  myfitnesspal: {
    searchTerms: ["MFP", "food"],
    needs: ["myfitnesspal-account"],
    steps: CONNECT,
    links: ["/docs/food"],
    support: "supported",
    lastChecked: CHECKED,
  },
  googlehealth: {
    searchTerms: ["Fitbit", "steps", "heart rate", "weight", "sleep"],
    needs: ["server-turned-on", "google-account"],
    steps: ["connect-google"],
    links: ["/docs/data-sources/google-health"],
    support: "supported",
    ownerSetsUp: true,
    lastChecked: CHECKED,
  },
  oura: {
    searchTerms: ["Oura Ring", "sleep", "steps", "heart rate"],
    needs: ["oura-export"],
    steps: ["request-export", "import-file"],
    limits: ["file-import"],
    links: ["/docs/data-sources/oura"],
    support: "limited",
    lastChecked: CHECKED,
  },
  homeassistant: {
    searchTerms: ["HA", "HACS", "Marketplace", "smart home"],
    needs: ["home-assistant"],
    steps: [
      "add-home-assistant-repository",
      "install-in-home-assistant",
      "connect-home-assistant",
      "check-home-assistant",
    ],
    links: [START],
    support: "supported",
    direction: "both",
    lastChecked: CHECKED,
  },
} as const satisfies Record<ConnectorId, Facts>;

const UPLOADERS = {
  loop: {
    searchTerms: ["DIY Loop", "LoopKit"],
    steps: SEND,
    links: [KEYS],
    support: "supported",
    lastChecked: CHECKED,
  },
  aaps: {
    searchTerms: ["AAPS", "Android APS"],
    steps: SEND,
    links: [KEYS],
    support: "supported",
    lastChecked: CHECKED,
  },
  trio: {
    searchTerms: [],
    steps: SEND,
    limits: ["trio-old-records"],
    links: [KEYS],
    support: "limited",
    lastChecked: CHECKED,
  },
  iaps: {
    searchTerms: ["FreeAPS"],
    steps: SEND,
    links: [KEYS],
    support: "supported",
    lastChecked: CHECKED,
  },
  rockit: {
    searchTerms: [],
    steps: SCAN,
    links: [],
    support: "supported",
    lastChecked: CHECKED,
  },
  xdrip: {
    searchTerms: ["xDrip"],
    steps: SCAN,
    links: [KEYS],
    support: "supported",
    lastChecked: CHECKED,
  },
  xdrip4ios: {
    searchTerms: ["xDrip for iOS", "xdripswift"],
    steps: SEND,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  zukka: {
    searchTerms: ["xDrip for iOS", "xDrip4iOS", "xdripswift"],
    steps: SEND,
    links: [START],
    support: "supported",
    lastChecked: "2026-12-30",
  },
  juggluco: {
    searchTerms: [],
    steps: SEND,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  spike: {
    searchTerms: [],
    steps: SEND,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  glucotracker: {
    searchTerms: [],
    steps: SEND,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  "nightscout-uploader": {
    searchTerms: ["android-uploader"],
    steps: SEND,
    links: [START],
    support: "supported",
    lastChecked: CHECKED,
  },
  prelude: {
    searchTerms: ["follower", "alarm"],
    steps: SCAN,
    links: [],
    support: "supported",
    direction: "out",
    lastChecked: CHECKED,
  },
} as const satisfies Record<UploaderId, Facts>;

/**
 * Without a brand name, the entry is a part of Nocturne or a kind of tool, and text.svelte.ts names
 * it.
 */
type NamedFacts = Facts &
  Pick<Product, "id" | "role" | "platforms"> &
  Partial<Pick<Product, "name">>;

const VIEWS = [
  {
    id: "member-account",
    searchTerms: ["invite", "caregiver", "parent", "partner"],
    platforms: [],
    role: "view",
    steps: ["invite-member"],
    links: ["/docs/sharing/members"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    // The same account in Nocturne, so the plan has one step for both. The setup offers a school less
    // access than a family.
    id: "school-account",
    searchTerms: ["invite", "school", "childcare", "nurse", "teacher"],
    platforms: [],
    role: "view",
    steps: ["invite-member"],
    links: ["/docs/sharing/members"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "guest-link",
    searchTerms: ["clinic", "doctor", "appointment"],
    platforms: [],
    role: "view",
    steps: ["create-guest-link"],
    links: ["/docs/sharing/guest-links"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "public-link",
    searchTerms: ["daycare", "classroom", "screen"],
    platforms: [],
    role: "view",
    steps: ["turn-on-public-link"],
    links: ["/docs/sharing/public-link"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "clock",
    searchTerms: ["bedside", "tablet", "nightstand"],
    platforms: ["Web"],
    role: "view",
    steps: ["make-clock", "open-clock"],
    links: ["/docs/sharing/clock"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "phone-browser",
    searchTerms: ["Safari", "Chrome", "website"],
    platforms: ["Web"],
    role: "view",
    steps: ["open-on-phone"],
    links: ["/docs/authentication/passkeys"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "browser-extension",
    searchTerms: ["Chrome", "Firefox", "toolbar"],
    platforms: ["Chrome", "Firefox"],
    role: "view",
    steps: ["open-guide"],
    links: ["/docs/browser-extension"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "windows-widget",
    searchTerms: ["PC", "Widgets Board"],
    platforms: ["Windows"],
    role: "view",
    steps: ["open-guide"],
    limits: ["store-listing-pending"],
    links: ["/docs/windows-widget"],
    support: "limited",
    lastChecked: CHECKED,
  },
  {
    id: "windows-tray",
    searchTerms: ["PC", "taskbar"],
    platforms: ["Windows"],
    role: "view",
    steps: [],
    links: [],
    support: "not-yet",
    lastChecked: CHECKED,
  },
  {
    id: "pebble",
    searchTerms: ["watch", "smartwatch"],
    platforms: ["Pebble"],
    role: "view",
    steps: [],
    links: [],
    support: "not-yet",
    lastChecked: CHECKED,
  },
  {
    id: "samsung-tv",
    searchTerms: ["television", "Tizen", "smart TV"],
    platforms: ["Samsung TV"],
    role: "view",
    steps: ["open-guide"],
    limits: ["tv-store-pending"],
    links: ["/docs/samsung-tv"],
    support: "limited",
    lastChecked: "2027-01-01",
  },
  {
    id: "alexa",
    name: "Alexa",
    searchTerms: ["Amazon", "Echo", "voice"],
    platforms: [],
    role: "view",
    needs: ["amazon-developer"],
    steps: ["open-guide"],
    links: ["/docs/connecting-apps/alexa"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "sugarmate",
    name: "Sugarmate",
    searchTerms: [],
    platforms: [],
    role: "view",
    steps: READ,
    links: ["/docs/migrating-from-nightscout"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "sugarpixel",
    name: "SugarPixel",
    searchTerms: ["Sugar Pixel", "Customtype One", "display"],
    platforms: [],
    role: "view",
    steps: READ,
    links: ["/docs/migrating-from-nightscout"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "nightwatch",
    name: "Nightwatch",
    searchTerms: [],
    platforms: ["Android"],
    role: "view",
    steps: READ,
    links: ["/docs/migrating-from-nightscout"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "loopfollow",
    name: "LoopFollow",
    searchTerms: ["Loop Follow"],
    // https://loopfollowdocs.org/, from the compatibility matrix.
    platforms: ["iOS", "macOS"],
    role: "view",
    steps: READ,
    links: [KEYS],
    support: "supported",
    lastChecked: CHECKED,
  },
] as const satisfies readonly (NamedFacts & { readonly id: PlanViewId })[];

const CHAT = ["link-chat-account", "add-channel"] as const;

/** The chat apps that the guide offers for alerts. */
export const CHAT_APPS = [
  "discord",
  "telegram",
  "slack",
  "whatsapp",
] as const satisfies readonly PlanAlertId[];

const ALERTS = [
  {
    id: "discord",
    name: "Discord",
    searchTerms: ["chat", "bot"],
    platforms: [],
    role: "alert",
    needs: ["server-turned-on", "chat-account"],
    steps: CHAT,
    links: ["/docs/bots/discord", "/docs/bots"],
    support: "supported",
    ownerSetsUp: true,
    relay: true,
    lastChecked: CHECKED,
  },
  {
    id: "slack",
    name: "Slack",
    searchTerms: ["chat", "bot"],
    platforms: [],
    role: "alert",
    needs: ["server-turned-on", "chat-account"],
    steps: CHAT,
    links: ["/docs/bots/slack", "/docs/bots"],
    support: "supported",
    ownerSetsUp: true,
    lastChecked: CHECKED,
  },
  {
    id: "telegram",
    name: "Telegram",
    searchTerms: ["chat", "bot"],
    platforms: [],
    role: "alert",
    needs: ["server-turned-on", "chat-account"],
    steps: CHAT,
    links: ["/docs/bots/telegram", "/docs/bots"],
    support: "supported",
    ownerSetsUp: true,
    lastChecked: CHECKED,
  },
  {
    id: "whatsapp",
    name: "WhatsApp",
    searchTerms: ["WA", "chat", "bot"],
    platforms: [],
    role: "alert",
    needs: ["server-turned-on", "chat-account"],
    steps: CHAT,
    limits: ["message-window"],
    links: ["/docs/bots/whatsapp", "/docs/bots"],
    support: "limited",
    ownerSetsUp: true,
    lastChecked: CHECKED,
  },
  {
    id: "email",
    searchTerms: ["email", "mail", "Resend"],
    platforms: [],
    role: "alert",
    needs: ["server-turned-on"],
    steps: ["add-channel"],
    links: ["/docs/alerts/email"],
    support: "supported",
    ownerSetsUp: true,
    lastChecked: CHECKED,
  },
  {
    id: "webhook",
    searchTerms: ["n8n", "automation", "IFTTT"],
    platforms: [],
    role: "alert",
    needs: ["webhook-receiver"],
    steps: ["open-guide", "add-channel"],
    links: ["/docs/connecting-apps/n8n"],
    support: "supported",
    lastChecked: CHECKED,
  },
  {
    id: "sms",
    searchTerms: ["SMS", "Twilio", "text message"],
    platforms: [],
    role: "alert",
    steps: [],
    links: [],
    support: "not-yet",
    lastChecked: CHECKED,
  },
  {
    id: "imessage",
    name: "iMessage",
    searchTerms: ["Apple Messages"],
    platforms: [],
    role: "alert",
    steps: [],
    links: [],
    support: "not-yet",
    lastChecked: CHECKED,
  },
  {
    id: "google-chat",
    name: "Google Chat",
    searchTerms: ["GChat"],
    platforms: [],
    role: "alert",
    steps: [],
    links: [],
    support: "not-yet",
    lastChecked: CHECKED,
  },
  {
    id: "ms-teams",
    name: "MS Teams",
    searchTerms: ["Microsoft Teams"],
    platforms: [],
    role: "alert",
    steps: [],
    links: [],
    support: "not-yet",
    lastChecked: CHECKED,
  },
] as const satisfies readonly (NamedFacts & { readonly id: PlanAlertId })[];

type NamedByGuide<T> = T extends { readonly name: string } ? never : T;

/** The products whose name is a label of the guide. */
export type OwnProductId = NamedByGuide<(typeof VIEWS)[number] | (typeof ALERTS)[number]>["id"];

/** A plan link holds these ids, so the app that reads it owns the list. */
export type ProductId = PlanProductId;

const PLATFORMS = {
  Android: ["Android"],
  iOS: ["iOS"],
  Desktop: ["Desktop"],
  Web: ["Web"],
  Mobile: ["iOS", "Android"],
} as const;

type Known = Pick<Product, "platforms" | "carries" | "late" | "role" | "direction"> &
  Partial<Pick<Product, "needs" | "leadsTo">>;

/** `name` is read when it is used, so that a label follows the language of the page. */
function complete(
  id: ProductId,
  name: () => string,
  facts: Facts,
  known: Known
): Product & { readonly id: ProductId } {
  return {
    limits: [],
    needs: [],
    ...known,
    ...facts,
    id,
    get name() {
      return name();
    },
  };
}

/** Everything the guide knows of Nocturne itself: each connector, app, view and alert destination. */
export const PRODUCTS: readonly (Product & { readonly id: ProductId })[] = [
  ...CONNECTOR_SOURCES.map(({ id, name }) =>
    complete(id, () => name, CONNECTORS[id], {
      platforms: [],
      direction: "in",
      ...sourceFacts(id),
    })
  ),
  ...UPLOADER_SOURCES.map(({ id, name, platform }) => {
    const known = sourceFacts(id);
    return complete(id, () => name, UPLOADERS[id], {
      platforms: PLATFORMS[platform],
      direction: "in",
      needs: known.role === "app" ? ["app-shows-glucose"] : [],
      ...known,
    });
  }),
  ...[...VIEWS, ...ALERTS].map((facts) =>
    complete(facts.id, () => ("name" in facts ? facts.name : ownName(facts.id)), facts, {
      platforms: facts.platforms,
      role: facts.role,
      direction: "out",
      carries: [],
      late: false,
    })
  ),
];

const byId = new Map<string, Product>(PRODUCTS.map((product) => [product.id, product]));

export function product(id: ProductId): Product {
  return byId.get(id)!;
}

/**
 * What a person can use beside the things of the other questions. It adds to the plan and changes
 * no other part of it.
 */
export const MORE_SOURCES = [
  "nightscout-uploader",
  "tidepool",
  "gluroo",
  "nocturneremote",
  "myfitnesspal",
  "googlehealth",
  "oura",
] as const satisfies readonly (ConnectorId | UploaderId)[];

/**
 * The accounts that send their treatments as one batch in a version before #8295: one switch of a
 * treatment brings all of them. The hosted site and the releases do not have #8295 yet, so beside
 * another source of the insulin or the carbs, each of these switches must be off. This ends with
 * #8296. What has no switch, such as the bolus calculations of Gluroo, comes with each switch of a
 * treatment after that too.
 */
export const ONE_BATCH: readonly ProductId[] = ["nightscout", "gluroo"];

/** The apps that read a sensor and send its glucose. */
export const SENSOR_APPS: readonly ProductId[] = UPLOADER_SOURCES.filter(
  ({ category }) => category === "Cgm"
).map(({ id }) => id);

export type Phone = "iphone" | "android";

/** The phone that an app is for, when it is for one kind only. */
export function onlyPhone(id: ProductId): Phone | undefined {
  const { platforms } = product(id);
  const [iphone, android] = [platforms.includes("iOS"), platforms.includes("Android")];
  if (iphone === android) return undefined;
  return iphone ? "iphone" : "android";
}

/** The product of each known OAuth client of Nocturne, by software id. */
export const CLIENT_PRODUCTS: Readonly<Record<string, ProductId>> = {
  "org.nightscout.trio": "trio",
  "com.eveningoutpost.dexdrip": "xdrip",
  "org.loopkit.loop": "loop",
  "info.nightscout.androidaps": "aaps",
  "app.rockit.aid": "rockit",
  "org.nightscout.cgm-remote-monitor": "nightscout",
  "com.tandemdiabetes.sugarmate": "sugarmate",
  "se.cornixit.nightwatch": "nightwatch",
  // The grant that one Nocturne user gives another, not an app.
  "com.nocturne.follower": "member-account",
  "dev.nocturne.prelude": "prelude",
  "dev.nocturne.pebble": "pebble",
  "com.nocturne.widget.windows": "windows-widget",
  "com.nocturne.tray": "windows-tray",
  "com.nocturne.tv": "samsung-tv",
  "com.nocturne.extension.chrome": "browser-extension",
  "com.nocturne.extension.firefox": "browser-extension",
  "io.home-assistant.nocturne": "homeassistant",
};

/** The upload app of each open-source system in the matrix. */
export const SYSTEM_PRODUCTS = {
  loop: "loop",
  trio: "trio",
  aaps: "aaps",
} as const satisfies Record<AlgorithmId, UploaderId>;

/**
 * How a system gets the glucose of a sensor, from the notes of the matrix: it reads the sensor
 * `itself`, or it takes the readings of the `maker-app`. A missing sensor has another way or none.
 * A way for only one version of a sensor is missing too, because the guide does not ask for it.
 */
export const SENSOR_ROUTE: Readonly<
  Record<AlgorithmId, Partial<Record<SensorId, "itself" | "maker-app">>>
> = {
  loop: {
    "dexcom-g6": "itself",
    "dexcom-g7": "maker-app",
    "dexcom-one-plus": "maker-app",
    "libre3-plus": "maker-app",
    "eversense-e3": "itself",
    "eversense-365": "itself",
  },
  trio: {
    "dexcom-g6": "itself",
    "dexcom-g7": "maker-app",
    "dexcom-one-plus": "maker-app",
    "libre3-plus": "maker-app",
  },
  aaps: {},
};

/** The AID apps that Nocturne takes uploads from and the matrix does not list. */
export type UnlistedSystem = "iaps" | "rockit";

/**
 * The pumps that each of them runs, from its own documentation. The matrix takes the place of an
 * entry when it lists the app.
 */
export const UNLISTED_SYSTEMS = {
  // https://github.com/Artificial-Pancreas/iAPS/blob/main/README.md#insulin-pumps
  iaps: [
    "omnipod-eros",
    "omnipod-dash",
    "omnipod-5",
    "medtrum-nano",
    "dana-i",
    "dana-rs",
    "medtronic-paradigm",
  ],
  // It has no public documentation.
  rockit: [],
} as const satisfies Record<UnlistedSystem, readonly PumpId[]>;

export const isUnlistedSystem = (id: string): id is UnlistedSystem => id in UNLISTED_SYSTEMS;

/*
 * Which connector reads what a device or its automation reports. Null is "not yet": Nocturne has no
 * way, or its docs do not say that the way covers this product.
 */

export const SENSOR_ACCOUNT = {
  "dexcom-g6": "dexcom",
  "dexcom-g7": "dexcom",
  "dexcom-one-plus": null,
  libre2: "librelinkup",
  "libre2-plus": "librelinkup",
  "libre3-plus": "librelinkup",
  "guardian-4": "carelink",
  "simplera-sync": "carelink",
  "eversense-e3": "eversense",
  "eversense-365": "eversense",
} as const satisfies Record<SensorId, ConnectorId | null>;

/**
 * The accounts that get the readings only from an app on a phone. Nobody checked CareLink, so it is
 * not in the list.
 */
export const PHONE_ACCOUNTS: readonly ProductId[] = ["dexcom", "librelinkup", "eversense"];

export const AUTOMATION_ACCOUNT = {
  SmartAdjust: "glooko",
  "CamAPS FX": "glooko",
  "Control-IQ": "tandem",
  "Control-IQ+": "tandem",
  SmartGuard: "carelink",
  TouchCare: null,
  "twiist Loop": "twiist",
} as const satisfies Record<OwnAutomation, ConnectorId | null>;

/** For a pump that no system runs. */
export const PUMP_ACCOUNT = {
  "omnipod-dash": "glooko",
  "omnipod-eros": null,
  "omnipod-5": "glooko",
  "dana-i": null,
  "dana-rs": null,
  "dana-r": null,
  "accu-chek-combo": null,
  "accu-chek-insight": null,
  "medtronic-paradigm": null,
  "tslim-x2": "tandem",
  "tandem-mobi": "tandem",
  "minimed-780g": "carelink",
  ypsopump: null,
  "medtrum-nano": null,
  "diaconn-g8": null,
  eopatch2: null,
  equil: null,
  twiist: "twiist",
} as const satisfies Record<PumpId, ConnectorId | null>;

export function isOwnAutomation(name: string): name is OwnAutomation {
  return name in AUTOMATION_ACCOUNT;
}
