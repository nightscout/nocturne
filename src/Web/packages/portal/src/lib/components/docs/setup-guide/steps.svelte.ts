import {
  CONNECTOR_SOURCES,
  type ConnectorId,
  type UploaderId,
} from "@nocturne/api-client/data-sources";
import {
  isTokenAppId,
  TOKEN_APPS,
  VIEWER_SCOPES,
  type TokenAppId,
} from "@nocturne/app/constants/token-apps";
import { HOME_ASSISTANT } from "@nocturne/app/constants/home-assistant";
import { formatList } from "@nocturne/app/utils/formatting";
import { LINKS } from "#lib/data/links.js";
import { RELEASE_KNOWS_GUIDE } from "#lib/data/nocturne-release.js";
import {
  isInstallStep,
  suggestedGuide,
  type InstallPlaceId,
  type InstallStepKind,
} from "../install/guide-ids.js";
import { installPlaces } from "../install/install-places.svelte.js";
import { permissionRows } from "../known-client-rows.js";
import { tokenPath } from "./app-screens.js";
import { installStepText } from "./install-steps.svelte.js";
import { matrix } from "./matrix.js";
import type { Chapter, ChapterId, Plan, PlanStep } from "./plan.js";
import {
  CHAT_APPS,
  MORE_SOURCES,
  ONE_BATCH,
  PHONE_ACCOUNTS,
  PRODUCTS,
  SYSTEM_PRODUCTS,
  product as productOf,
  type DataKind,
  type NeedId,
  type ProductId,
  type Product,
  type StepKind,
} from "./products.js";
import type { StillOn } from "./still-on.js";
import { NO_PHONE, voice, type Asker } from "./questions.svelte.js";
import { limitText, needText, waitText } from "./text.svelte.js";
import type { Device, DocsPath, Fix, QuestionAction, StepText } from "./types.js";

/*
 * What each step says, for every product. A menu path, a time or a price stands here only when a
 * page of the docs or of the product says it.
 */

export interface StepReader {
  readonly asker: Pick<Asker, "self" | "name">;
  readonly who?: "self" | "caregiver" | "helper";
  readonly phone?: Asker["phone"];
  /** Only a receiver or a reader shows the readings. */
  readonly noApp?: boolean;
  readonly server?: InstallPlaceId;
  readonly hosting?: "hosted" | "self-hosted";
  readonly pump?: string;
  /** What has alarms of its own. Missing when a question about it is open. */
  readonly alarms?: readonly ("sensor" | "pump" | { readonly app: string })[];
  /** The data goes to Nightscout now. */
  readonly moves?: boolean;
  /** The person saw the first reading, and nothing sends the next ones now. */
  readonly lacksReadings?: boolean;
  /** Accounts that alone have the glucose now, each with the source that takes their place. */
  readonly keepsGlucose?: Readonly<Partial<Record<ProductId, ProductId>>>;
  /** Accounts whose switches the person turned off for an earlier plan. */
  readonly switchedOff?: readonly ProductId[];
  /** The setup of Nocturne has a step for something in the plan. */
  readonly forSetup?: boolean;
  /** The plan goes to that setup with the button, and the setup knows it. */
  readonly carries?: boolean;
  /**
   * The address of the person's site, when the guide knows it. It is only for what the screen
   * shows: a title goes to the history of the browser, and a title and `sees` go into a question
   * for other people, so neither has it.
   */
  readonly site?: string;
}

const siteWords = ({ site }: StepReader) => site ?? "the address of your Nocturne site";

/**
 * What a bot calls the site. A provider puts it at the start of the address. On an own server the
 * address has only the domain, and the owner selected the name in the setup.
 */
function botName({ site, hosting }: StepReader): {
  readonly name?: string;
  readonly words: string;
} {
  if (hosting === "self-hosted") {
    return { words: "the slug that you selected in the setup of your site" };
  }
  const name = hosting === "hosted" && site ? new URL(site).hostname.split(".")[0] : undefined;
  return {
    name,
    words: name ?? "the name of your site. For myfamily.example.com, that is myfamily",
  };
}

const CONNECTORS = { path: "/settings/connectors" } as const;
const OPEN_CONNECTORS = () => ({ label: "Open Connectors & apps", ...CONNECTORS });

const isUploader = (id: string): id is UploaderId =>
  PRODUCTS.some((known) => known.id === id && known.platforms.length > 0 && known.role === "app") ||
  id === "prelude";

/** The product to select in Nocturne. A release without Zukka has the app that Zukka is a build of. */
function inNocturne({ id, name }: Pick<Product, "id" | "name">): Pick<Product, "id" | "name"> {
  return id === "zukka" && !RELEASE_KNOWS_GUIDE ? productOf("xdrip4ios") : { id, name };
}

/** Why the step says another name than the app of the person. */
function notListed(product: Pick<Product, "id" | "name">): string[] {
  const { id, name } = inNocturne(product);
  if (id === product.id) return [];
  return [
    `Nocturne does not have ${product.name} in its list yet, and ${name} has the same settings.`,
  ];
}

/**
 * These apps send the name of the transmitter or the sensor with a reading. An older release waits
 * for the name of the app, and never says that the data arrives.
 */
const waitsForever = (id: string) =>
  !RELEASE_KNOWS_GUIDE && ["xdrip4ios", "zukka", "juggluco", "spike"].includes(id);

/** The page of a connector, or the setup of an app, on the person's own Nocturne. */
function setupAction(product: Pick<Product, "id" | "name">) {
  const { id, name } = inNocturne(product);
  if (!isUploader(id)) return { label: "Open Connectors & apps", ...CONNECTORS };
  // @wc-ignore
  return { label: `Open ${name} in Nocturne`, path: `/settings/connectors?connect=${id}` as const };
}

const isMoreSource = (id: string) => MORE_SOURCES.some((source) => source === id);

/** The name in the list of connections. Nightscout Uploader signs each reading as `dexcom`. */
const nameInList = (product: Pick<Product, "id" | "name">) =>
  product.id === "nightscout-uploader" ? productOf("dexcom").name : inNocturne(product).name;

const isConnector = (id: string): id is ConnectorId =>
  CONNECTOR_SOURCES.some((source) => source.id === id);

/** The page of a connector, which has its sign-in and its switch. */
export function connectorAction({ id, name }: Pick<Product, "id" | "name">) {
  if (!isConnector(id)) return { label: "Open Connectors & apps", ...CONNECTORS };
  // @wc-ignore
  return { label: `Open ${name} in Nocturne`, path: `/settings/connectors/${id}` as const };
}

/** What to select where the sign-in form of a connector has a server or a region. */
function serverText(id: string): string | undefined {
  switch (id) {
    case "dexcom":
      return "Select the server: “US” for an account from the United States, or “EU” for most other countries.";
    case "eversense":
      return "Select the server: in the United States, or outside the United States.";
    case "tandem":
      return "Select the region of the account: “US” or “EU”.";
    case "librelinkup":
      return "Select the region of the account. Nocturne shows “EU” first.";
    case "carelink":
      return "Select the region of the account.";
    case "glooko":
      return "Leave the server on “Automatic”.";
    case "tidepool":
      return "Leave the server on “US”.";
    default:
      return undefined;
  }
}

/** The help for a sign-in that Nocturne does not accept. The server comes first: it has a default. */
function signInFix({ id, name }: Pick<Product, "id" | "name">): string {
  return serverText(id)
    ? `Make sure that the server or the region is correct. Then sign in to ${name} itself with the same data. If that works, enter it in Nocturne again.`
    : `Sign in to ${name} itself with the same data. If that works, enter it in Nocturne again.`;
}

/** The devices and apps that have alarms, by the names that this person knows. */
export function alarmSources({ asker, alarms = [] }: StepReader): string {
  if (alarms.length === 0) return asker.self ? "your devices" : "the devices";
  return formatList(
    alarms.map((source) => {
      if (typeof source === "object") return source.app;
      return source === "sensor" ? "the sensor" : "the pump";
    })
  );
}

const alarmsOn = (reader: StepReader) => `The alarms of ${alarmSources(reader)} are on.`;

/** A product in a sentence. The name of a part of Nocturne is a common noun. */
function inSentence({ id, name }: Pick<Product, "id" | "name">): string {
  switch (id) {
    case "browser-extension":
      return "the browser extension";
    case "windows-widget":
      return "the Windows 11 widget";
    case "samsung-tv":
      return "the Samsung TV app";
    case "windows-tray":
      return "the Windows tray app";
    default:
      return name;
  }
}

type LeavesOff = NonNullable<PlanStep["leavesOff"]>;

interface SyncSwitch {
  readonly label: string;
  /** The data that it goes with. An account keeps one with "nothing" on, whatever the plan has. */
  readonly goesWith: DataKind | "nothing";
}

/**
 * The switches of a connector, by the type of data, with their labels in Nocturne. More than the
 * doses go with the insulin, because two copies of them are not safe:
 *
 * - Nocturne reads the newest profile and does not look at its source (`ProfileStoreTimeline`), and
 *   the bolus wizard preview calculates from it. State spans have the profile switches.
 * - It reads the insulin on board from the device statuses of all sources (`DeviceReadings`).
 * - It can join two copies of a device event or of a bolus calculation (`DuplicateMatching`), and not
 *   each pair: the names of a site change differ, and so do the times of a correction.
 *
 * The values of a meter and the rest are not added up, and no dose comes from them.
 */
export function syncSwitches(): Readonly<Record<string, SyncSwitch>> {
  return {
    Glucose: { label: "Sync glucose", goesWith: "glucose" },
    Boluses: { label: "Sync boluses", goesWith: "insulin" },
    TempBasals: { label: "Sync temp basals", goesWith: "insulin" },
    BasalInjections: { label: "Sync basal injections", goesWith: "insulin" },
    BolusCalculations: { label: "Sync bolus calculations", goesWith: "insulin" },
    Profiles: { label: "Sync profiles", goesWith: "insulin" },
    DeviceStatus: { label: "Sync device status", goesWith: "insulin" },
    DeviceEvents: { label: "Sync device events", goesWith: "insulin" },
    StateSpans: { label: "Sync state spans", goesWith: "insulin" },
    CarbIntake: { label: "Sync carb intake", goesWith: "carbs" },
    ManualBG: { label: "Sync manual BG", goesWith: "nothing" },
    Notes: { label: "Sync notes", goesWith: "nothing" },
    Activity: { label: "Sync activity", goesWith: "nothing" },
    Food: { label: "Sync food", goesWith: "nothing" },
    HeartRate: { label: "Sync heart rate", goesWith: "nothing" },
    Sleep: { label: "Sync sleep", goesWith: "nothing" },
  };
}

/** The types that an account has a switch for, in the order of the list above. */
const typesOf = (
  product: ProductId | undefined,
  when: (goesWith: SyncSwitch["goesWith"]) => boolean
) =>
  Object.entries(syncSwitches())
    .filter(([type, { goesWith }]) => hasType(product, type) && when(goesWith))
    .map(([type]) => type);

const switchesOf = (...of: Parameters<typeof typesOf>): string =>
  formatList(typesOf(...of).map((type) => `“${syncSwitches()[type].label}”`));

function hasType(product: ProductId | undefined, type: string): boolean {
  const types: readonly string[] =
    CONNECTOR_SOURCES.find(({ id }) => id === product)?.dataTypes ?? [];
  return types.includes(type);
}

const goesWithOne =
  (kinds: readonly DataKind[]) =>
  (goesWith: SyncSwitch["goesWith"]): boolean =>
    kinds.some((kind) => kind === goesWith);

/** Which switches an account leaves off. One that sends a batch leaves off all its treatments. */
function leftOff(product: ProductId | undefined, leavesOff: LeavesOff) {
  const isOff = goesWithOne(leavesOff.map(({ kind }) => kind));
  const isBatch = product !== undefined && ONE_BATCH.includes(product);
  return isBatch && (isOff("insulin") || isOff("carbs"))
    ? (goesWith: SyncSwitch["goesWith"]) => goesWith !== "glucose" || isOff("glucose")
    : isOff;
}

/** The types that the step of an account keeps on. */
export const keepsOn = (
  { product, leavesOff = [] }: PlanStep,
  keepsGlucose?: StepReader["keepsGlucose"]
): readonly string[] => {
  const stays = product && keepsGlucose?.[product] !== undefined;
  const isOff = leftOff(
    product,
    leavesOff.filter(({ kind }) => !(stays && kind === "glucose"))
  );
  return typesOf(product, (goesWith) => !isOff(goesWith));
};

const TWICE = () => "With both on, a dose or a meal can count two times.";

const ONLY_ONE = (name: string) =>
  `If only ${name} has the glucose now, leave only “Sync glucose” on until another source shows a reading.`;

function noTherapyText(doses: ProductId): string[] {
  return isConnector(doses) && !hasType(doses, "Profiles")
    ? [`${productOf(doses).name} does not send therapy settings, so enter them in Nocturne.`]
    : [];
}

/** Why the plan has no steps for an account, and what to do when it is on already. */
export function leftOutText({
  what,
  by,
  doses,
  later,
  lacksGlucose,
}: Plan["leftOut"][number]): string[] {
  const { name } = productOf(what);
  if (lacksGlucose) {
    return [
      `In this plan, ${productOf(doses).name} sends the insulin and the carbs, and no source has the glucose. Connect ${name} only for the glucose.`,
      `Leave only “Sync glucose” on, and turn off all the other switches that start with “Sync”. If they are on, a dose or a meal can count two times.`,
    ];
  }
  if (later) {
    return [
      `Nightscout can send the same data for now. Connect ${name} only after the step “Turn the Nightscout connection off”.`,
      `Is ${name} on in Nocturne already? Then turn it off until that step. ${TWICE()} ${ONLY_ONE(name)}`,
    ];
  }
  const names = formatList(by.map((id) => productOf(id).name));
  return [
    by.length === 1
      ? `In this plan, ${names} sends the glucose, the insulin and the carbs. Do not connect ${name}.`
      : `In this plan, ${names} send the glucose, the insulin and the carbs. Do not connect ${name}.`,
    `The meter values and the notes of ${name} then do not come to Nocturne.`,
    ...noTherapyText(doses),
    `Is ${name} on in Nocturne already? Then turn it off before you connect ${productOf(doses).name}. ${TWICE()} ${ONLY_ONE(name)}`,
  ];
}

interface StillOnText {
  readonly title: string;
  readonly lead: string;
  readonly lines: readonly string[];
  /** What the person says when it is done. Missing when a step asks it, or when it is too early. */
  readonly done?: string;
}

/** For an account that is on and that does not fit the plan. */
export function stillOnText(
  { what, form, doses, dosesAreOn = false, glucose, losesDoses }: StillOn,
  reader: StepReader,
  onPaper = false
): StillOnText {
  const { name } = productOf(what);
  const isNightscout = what === "nightscout";
  // The site of Nightscout stays on: other people can use it.
  const it = isNightscout ? "the Nightscout connection" : name;
  const other = doses && productOf(doses).name;
  const waits = other !== undefined && !dosesAreOn;
  const first = `${name} is on in Nocturne. In this plan, the doses come from ${other}. ${TWICE()}`;
  const keepAlarms = `Keep the alarms of ${alarmSources(reader)} on.`;
  const gap = waits
    ? [
        [
          `Until ${other} is connected, Nocturne shows no new doses.`,
          ...(reader.pump ? ["This changes nothing on the pump."] : []),
          keepAlarms,
        ].join(" "),
      ]
    : glucose
      ? [keepAlarms]
      : [];
  const lead = waits
    ? `Do this on the day that you connect ${other}, before you connect it`
    : "Do this now";
  const waitsForReading = (source: ProductId) =>
    [
      `Leave it on until the first reading from ${productOf(source).name} shows.`,
      isNightscout
        ? "Then turn the connection off in Nocturne. The Nightscout site can stay on."
        : `Then turn ${name} off in Nocturne.`,
      ...(onPaper ? [] : ["This plan tells you when."]),
    ].join(" ");

  switch (form) {
    case "step":
      return {
        title: `Turn off the insulin and the carbs of ${name}`,
        lead,
        lines: [
          first,
          onPaper
            ? `Do the step about the sign-in of ${name} again. Change only the switches, and save.`
            : "The step about the sign-in opens. Change only the switches, and save.",
          ...gap,
        ],
      };
    case "glucose":
      return {
        title: `Leave only the glucose of ${name} on`,
        lead,
        lines: [
          first,
          `Open ${name} in Nocturne. Leave only “Sync glucose” on, and turn off all the other switches that start with “Sync”.`,
          glucose && glucose !== what
            ? `Do not turn ${it} off before the first reading from ${productOf(glucose).name} shows. Until then, no other source has the glucose.`
            : `No other source in this plan has the glucose, so do not turn ${it} off.`,
          ...gap,
        ],
        done: "Only “Sync glucose” is on now",
      };
    case "switches":
      return {
        title: `Turn on the switches of ${name} again`,
        lead: "Do this now",
        lines: [
          `For an earlier plan, you turned off some switches of ${name}. This plan needs them on.`,
          `Open ${name} in Nocturne, and make sure that all the switches that start with “Sync” are on.`,
        ],
        done: "All the switches are on now",
      };
    case "later":
      return {
        title: losesDoses
          ? isNightscout
            ? "The Nightscout connection is still on"
            : `${name} is still on`
          : `Only the glucose of ${name} is on in Nocturne`,
        lead: "For later",
        lines: [...(glucose ? [waitsForReading(glucose)] : []), keepAlarms],
      };
    case "off":
      return {
        title: isNightscout ? "Turn the Nightscout connection off" : `Turn ${name} off in Nocturne`,
        lead,
        lines: [
          other
            ? first
            : `${name} is on in Nocturne, and this plan does not use it. Another source shows the glucose, so you do not need the same readings twice.`,
          ...(losesDoses ? [`Nocturne then gets no insulin and no carbs from ${name}.`] : []),
          ...gap,
        ],
        done: "It is off now",
      };
  }
}

/** Why an account leaves off its therapy settings, and where they come from then. */
function therapyText(product: ProductId | undefined, leavesOff: LeavesOff): string[] {
  const insulin = leavesOff.find(({ kind }) => kind === "insulin");
  if (!hasType(product, "Profiles")) return [];
  if (!insulin) {
    return [
      "Did a person enter the therapy settings in Nocturne by hand? Then turn “Sync profiles” off too. If it is on, the settings from here take their place.",
    ];
  }
  // “All the other switches” is clear when only the glucose stays on.
  const why = ONE_BATCH.includes(product!)
    ? []
    : [
        hasType(product, "DeviceStatus")
          ? "“Sync profiles” has the therapy settings, and “Sync device status” has the status of the pump. Each must come from one place, so leave both off here."
          : "“Sync profiles” has the therapy settings. They must come from one place, so leave it off here.",
      ];
  const text = [...why, ...noTherapyText(insulin.by)].join(" ");
  return text ? [text] : [];
}

/** What an account does when Nightscout is off already, when it then brings more. */
function withoutNightscoutText(product: ProductId | undefined, leavesOff: LeavesOff): string[] {
  if (!leavesOff.some(({ untilNightscoutIsOff }) => untilNightscoutIsOff)) return [];
  const stays = leavesOff.filter((each) => !each.untilNightscoutIsOff).map(({ kind }) => kind);
  const then =
    stays.length > 0
      ? `turn off only ${switchesOf(product, goesWithOne(stays))}, and leave all the others on.`
      : "leave all the switches that start with “Sync” on.";
  return [
    "If Nightscout does not have this data, do not expect it in Nocturne until Nightscout is off.",
    `Later, the step “Turn the Nightscout connection off” says what to turn on again. If that connection is off already, ${then}`,
  ];
}

/** It says what each switch must be, because an earlier answer can have asked for something else. */
function leaveOffText(
  { leavesOff: all = [], product }: PlanStep,
  { keepsGlucose, switchedOff }: Pick<StepReader, "keepsGlucose" | "switchedOff">
): string[] {
  const glucose = product && keepsGlucose?.[product];
  const leavesOff = glucose ? all.filter(({ kind }) => kind !== "glucose") : all;
  const isAccount = product && isMoreSource(product) && productOf(product).role === "account";
  if (leavesOff.length === 0) {
    return isAccount || (product && switchedOff?.includes(product))
      ? [
          "Make sure that all the switches that start with “Sync” are on.",
          ...therapyText(product, leavesOff),
        ]
      : [];
  }
  const kinds = leavesOff.map(({ kind }) => kind);
  const isOff = leftOff(product, leavesOff);
  const isBatch = product !== undefined && ONE_BATCH.includes(product);
  const from = formatList(
    [...new Set(leavesOff.map(({ by }) => by))].map((id) => productOf(id).name)
  );
  const [insulin, carbs] = [kinds.includes("insulin"), kinds.includes("carbs")];
  const twice =
    insulin && carbs
      ? "If it also comes from here, a dose or a meal can count two times."
      : insulin
        ? "If it also comes from here, a dose can count two times."
        : carbs
          ? "If it also comes from here, a meal can count two times."
          : "You do not need the same readings from two places.";
  return [
    // With the insulin, more must be off than stays on, and a person must not miss one of them.
    ...(insulin
      ? [
          `Before you save, leave only ${switchesOf(product, (goesWith) => !isOff(goesWith))} on. Turn off all the other switches that start with “Sync”.`,
          ...(isBatch
            ? [
                `Nocturne then gets only the glucose from ${productOf(product).name}, and no insulin, carbs, meter values or notes.`,
              ]
            : []),
          `The other data comes from ${from}. ${twice}`,
        ]
      : [
          `Before you save, turn off ${switchesOf(product, isOff)}. This data comes from ${from}. ${twice}`,
          "Make sure that all the other “Sync” switches are on.",
        ]),
    ...(glucose && all.length > leavesOff.length
      ? [
          `Leave “Sync glucose” on until the first reading from ${productOf(glucose).name} shows. Then turn it off too.`,
        ]
      : []),
    ...therapyText(product, leavesOff),
    ...withoutNightscoutText(product, leavesOff),
  ];
}

const gapText = ({ before }: PlanStep): string[] =>
  before
    ? [
        `Do the next steps on the same day. Until ${productOf(before).name} is on, Nocturne gets no insulin and no carbs.`,
      ]
    : [];

/** What an account brings from the day that Nightscout does not. */
const turnOnText = ({ turnsOn = [] }: PlanStep): string[] =>
  turnsOn.flatMap(({ product, kinds, staysOff }) => {
    const { name } = productOf(product);
    const but =
      staysOff.length > 0 ? `, but leave ${switchesOf(product, goesWithOne(staysOff))} off` : "";
    return [
      `Then open ${name} in Nocturne. Turn on all the switches that start with “Sync”${but}. Until now, this data could come only from Nightscout.`,
      ...(kinds.includes("insulin")
        ? [
            hasType(product, "Profiles")
              ? "After that, look at the therapy settings in Nocturne. Make sure that they are the same as the ones that you use now."
              : `${name} does not send therapy settings. When they change, enter them in Nocturne.`,
          ]
        : []),
    ];
  });

const pages = (links: readonly string[]) =>
  links.filter((link): link is DocsPath => link.startsWith("/docs/"));

const SIGN_IN_AGAIN = (): Fix => ({
  problem: "Nocturne asks me to sign in",
  fix: "Use the account that you made for your site.",
});
const NO_CONNECTION = (): Fix => ({
  problem: "The page does not open",
  fix: "Make sure that this device is online. Then open the page again.",
});
const KEEP_OPEN = () => "Nocturne shows a token one time, so keep the page open.";
const LOST_TOKEN = (action: Fix["action"] = OPEN_CONNECTORS()): Fix => ({
  problem: "I closed the page before I copied the token",
  fix: "Nocturne shows a token one time. Create a new one, and revoke the old one.",
  action,
});

/**
 * The step that makes a token in the box that the link opens. TOKEN_APPS gives the label and the
 * access to the box, to these words and to the picture.
 */
function tokenStep(id: TokenAppId | undefined, name: string): Omit<StepText, "title"> {
  const app = id && TOKEN_APPS[id];
  const rows = permissionRows(app?.scopes ?? VIEWER_SCOPES);
  // A release that does not know the parameter opens the page without the box. A site can also be
  // newer than the release, so the words for that case fit both.
  const action = {
    label: RELEASE_KNOWS_GUIDE ? "Create the token in Nocturne" : "Open Connectors & apps",
    path: tokenPath(id),
  };
  const label = app?.label ?? name;
  return {
    body: RELEASE_KNOWS_GUIDE
      ? [
          app
            ? `The button opens “Create API token”. The label is ${label}.`
            : `The button opens “Create API token”. Enter ${label} as the label.`,
        ]
      : [
          "Open Connectors & apps. If “Create API token” does not open there, select “Add a connection”, and then “An app on your phone or computer”. Below “Set up manually”, select “Create API token”.",
          `Enter ${label} as the label. Set All health data to No access. The other rows of health data open after that. Until then, they are locked.`,
        ],
    access: {
      lead: RELEASE_KNOWS_GUIDE && app ? "The permissions are:" : "Then set the permissions:",
      rows,
      then: [
        RELEASE_KNOWS_GUIDE && app
          ? "No other permission is set. Make sure that this is correct, and then select “Create token”."
          : "Leave all other permissions at No access. Then select “Create token”.",
        ...(app
          ? []
          : [
              `This token gives only a small access, and ${name} may need more. If data is missing in ${name}, create a new token and set only that data to Read.`,
            ]),
        KEEP_OPEN(),
      ],
    },
    device: "here",
    picture: id && { kind: "screenshot", id: `api-token-${id}`, opened: true },
    action,
    sees: "A token with a button to copy it.",
    fixes: [
      LOST_TOKEN(action),
      ...(app && rows.length === 1
        ? [
            {
              problem: `Data is missing in ${name}`,
              fix: "Create a new token and set that data to Read too. Enter the new token in the app, and revoke the old one.",
            },
          ]
        : []),
      ...(RELEASE_KNOWS_GUIDE
        ? [
            {
              problem: "The box “Create API token” does not open",
              fix: "Your Nocturne can be older than this guide. Update it, and then open the page again.",
            },
          ]
        : [
            {
              problem: "“Create API token” is not in the list",
              fix: "Nocturne can ask you to sign in again first. Select “Sign in”, and then do this step again.",
            },
          ]),
      {
        problem: "Nocturne says that a permission is above my own access",
        fix: "Ask the owner of the site to create this token.",
      },
    ],
  };
}

/** The token is for this site, and the other site makes it. A button would open the wrong site. */
function otherSiteToken(): StepText {
  return {
    title: "Create a token on the other Nocturne site",
    body: [
      "The other site must have the data of the same person as your site. Do not connect the site of a different person.",
      "A token is a password for one app. With it, your site can read the other site.",
      "Open the other site and sign in there. In Connectors & apps, select “Add a connection”, and then “An app on your phone or computer”. Below “Set up manually”, select “Create API token”.",
      "Enter a label, such as the name of your site.",
    ],
    access: {
      lead: "Then set the permissions:",
      rows: permissionRows(["health.read"]),
      then: [
        "Leave all other permissions at No access. Then select “Create token”.",
        "Nocturne shows a token one time, so keep the page open.",
      ],
    },
    device: "here",
    sees: "A token with a button to copy it, on the other site.",
    fixes: [
      {
        problem: "I cannot sign in on the other site",
        fix: "Ask a person who can sign in there to create the token. Give the token only to your own site.",
      },
      {
        problem: "I closed the page before I copied the token",
        fix: "Create a new one on the other site, and revoke the old one.",
      },
    ],
  };
}

/** What the page of a connector asks for. */
function accountText({ id, name }: Pick<Product, "id" | "name">): {
  readonly title: string;
  /** Where the other app shows what the page asks for. */
  readonly where?: string;
  readonly body: string;
  readonly fix: string;
} {
  switch (id) {
    case "gluroo":
      return {
        title: `Enter the address and the secret of ${name}`,
        where:
          "In Gluroo, open “Connections”, and then “DIY / Nightscout (Loop)”. Generate the credentials there: they are the address and the secret. If you cannot find this page, open “Menu”, “Settings”, and then “Gluroo Global Connect Nightscout”.",
        body: "In Nocturne, enter the address in “URL” and the secret in “API secret”. Do not enter them in this guide.",
        fix: "Copy the address and the secret of Gluroo Global Connect again. Make sure that there is no space before or after them.",
      };
    case "nocturneremote":
      return {
        title: "Enter the address and the token of the other site",
        body: "In “URL”, enter the address of the other site, and in “Access token” the token that you made there. Enter them only in Nocturne, and not in this guide.",
        fix: "Open the other site in the browser and copy its address again. Then create a new token there, and enter it.",
      };
    default:
      return {
        title: `Enter the sign-in for ${name}`,
        body: "Enter it only in Nocturne, and not in this guide.",
        fix: signInFix({ id, name }),
      };
  }
}

/** The device in words, for the line above the title. `app` is what a viewer uses. */
export function deviceText(device: Device, { asker, phone }: StepReader, app?: string): string {
  switch (device) {
    case "here":
      return "On this phone or computer";
    case "computer":
      return "On a computer";
    case "server":
      return "On your server";
    case "bedside":
      return "On the screen beside the bed";
    case "alarms":
      return voice(asker, "On your devices", `On ${asker.name}'s devices`, "On their devices");
    case "viewer":
      if (app) return `On the device that has ${app}`;
      if (!asker.self) return "On the phone of the person who looks at the glucose";
      return phone === NO_PHONE ? "On your phone" : "On the phone that shows the glucose";
    case "wearer": {
      const { name } = asker;
      if (phone === "iphone") {
        return voice(asker, "On your iPhone", `On ${name}'s iPhone`, "On their iPhone");
      }
      if (phone === "android") {
        return voice(
          asker,
          "On your Android phone",
          `On ${name}'s Android phone`,
          "On their Android phone"
        );
      }
      return voice(asker, "On your phone", `On ${name}'s phone`, "On their phone");
    }
  }
}

type AboutProduct = Pick<Product, "id" | "name" | "role" | "links" | "limits" | "relay">;

interface About {
  readonly step: PlanStep;
  /** The product or the follower app of the step. */
  readonly product: AboutProduct;
  /** The step is a part of Nocturne's own first-run setup, which is open already. */
  readonly inSetup: boolean;
  readonly reader: StepReader;
}

/** What may not arrive in an account when no app on a phone can send to it. */
function doubtWithoutPhone(id: string, { phone, noApp }: StepReader): string[] {
  return id === "carelink" && (phone === NO_PHONE || noApp)
    ? [
        "CareLink may not get new data without an app on a phone. Connect CareLink as the plan says. If no data arrives, go on with another part of the plan.",
      ]
    : [];
}

/** What to have ready before the site, outside Nocturne. */
function prepare(need: NeedId | undefined, { step, product, reader }: About): StepText {
  const { name } = product;
  const nothing = {
    problem: "I do not have it now",
    fix: "Your plan stays here. Come back when you have it.",
  };
  const account = (sees: string): Omit<StepText, "title"> => ({
    body: ["Nocturne signs in with this account later. Do not enter the password in this guide."],
    device: "here",
    sees,
    fixes: [
      {
        problem: "I do not know the password",
        fix: `Use the sign-in page of ${name} to get a new one. Then sign in to the app of ${name} again.`,
      },
      nothing,
    ],
  });
  const onPhone =
    reader.phone === NO_PHONE && step.product && PHONE_ACCOUNTS.includes(step.product)
      ? ["A receiver or a reader is not sufficient. The app must run on a phone."]
      : [];
  switch (need) {
    case "dexcom-share":
      return {
        title: "Turn on Share in the Dexcom app",
        body: [
          "Nocturne reads the glucose that the Dexcom app shares.",
          ...onPhone,
          "Keep the user name and the password of that Dexcom account ready. Do not enter them in this guide.",
        ],
        device: "wearer",
        sees: "Share is on, and the Dexcom app shows a glucose number.",
        calm: "The sensor and the alarms of the Dexcom app work as before.",
        fixes: [
          {
            problem: "The Dexcom app shows no number",
            fix: "Wait until the app shows a number again. Then continue here.",
          },
          nothing,
        ],
      };
    case "librelinkup-follower":
      return {
        title: "Have a LibreLinkUp account that follows the sensor",
        body: [
          "LibreLinkUp is the app for followers. Nocturne reads the glucose with the account of a follower.",
          ...onPhone,
          "Keep the email address and the password of that account ready. Do not enter them in this guide.",
        ],
        device: "wearer",
        sees: "A glucose number in the LibreLinkUp app.",
        fixes: [
          {
            problem: "LibreLinkUp shows no number",
            fix: "Nocturne then gets none either. Invite the account again from the app of the sensor, and accept the invitation in LibreLinkUp.",
          },
          nothing,
        ],
      };
    case "eversense-follower":
      return {
        title: "Have an Eversense NOW account that follows the sensor",
        body: [
          "Nocturne reads the glucose with the account of a follower.",
          ...onPhone,
          "Keep the sign-in of that account ready. Do not enter it in this guide.",
        ],
        device: "wearer",
        sees: "A glucose number in the Eversense NOW app.",
        fixes: [nothing],
      };
    case "twiist-follower":
      return {
        title: "Have an account that follows the person with the pump",
        body: ["Nocturne reads the data of the pump with the account of a follower."],
        device: "wearer",
        sees: "The data of the pump, when you sign in with that account.",
        fixes: [nothing],
      };
    case "app-shows-glucose":
      return {
        title: `Have the phone with ${name} ready`,
        body: [
          `Nocturne makes an address and a key for ${name}. A later step enters them on that phone.`,
          `${name} works as before, and nothing changes there now.`,
        ],
        device: "wearer",
        sees: `A glucose number in ${name}.`,
        fixes: [
          {
            problem: `${name} shows no number`,
            fix: `Wait until ${name} works as usual. Then continue here.`,
          },
        ],
      };
    case "nightscout-secret":
      return {
        title: "Find the address and the API secret of Nightscout",
        body: [
          "Open Nightscout in the browser and copy its address. Nightscout stays on, and nothing changes there.",
          "If the site needs its API secret to show data, Nocturne needs it too. Do not enter it in this guide.",
        ],
        device: "here",
        sees: "The address and the API secret, in your password manager or on paper.",
        fixes: [
          {
            problem: "I do not know the API secret",
            fix: "The person or the service that runs Nightscout can have it. It is the setting API_SECRET.",
          },
          {
            problem: "I do not know the address",
            fix: "Look in the settings of an app that shows Nightscout.",
          },
        ],
      };
    case "carelink-account":
      return {
        title: "Find the CareLink sign-in",
        ...account("The CareLink user name, the password and the region of the account."),
        body: [
          "You sign in on the page of CareLink later. Nocturne does not get the password. Do not enter it in this guide.",
          ...doubtWithoutPhone("carelink", reader),
        ],
      };
    case "tandem-account":
      return {
        title: "Find the Tandem Source sign-in",
        ...account("The Tandem Source sign-in, the password and the region of the account."),
      };
    case "glooko-account":
      return {
        title: "Find the Glooko sign-in",
        ...account("The sign-in of the Glooko account that gets the data of the pump."),
      };
    default:
      return {
        title: `Have ${name} ready`,
        ...account(`The sign-in for ${name}.`),
      };
  }
}

/** The answers for the first screens of Nocturne's setup, in its order. */
function firstAnswers({ who, asker, carries }: StepReader, moves: boolean) {
  const answers: Record<NonNullable<StepReader["who"]>, string> = {
    self: "“Me”",
    caregiver: "“Someone I care for”",
    helper: "“I'm setting it up for someone else”",
  };
  return [
    ...(carries
      ? [
          {
            asks: "Use the plan from your link?",
            answer: "“Use this plan”. Nocturne then marks what you selected.",
          },
        ]
      : []),
    { asks: "Who is Nocturne for?", answer: answers[who ?? "self"] },
    {
      asks: "How are you arriving?",
      answer: moves
        ? voice(
            asker,
            "“Migrate my Nightscout data”",
            `“Migrate ${asker.name}'s Nightscout data”`,
            "“Migrate Nightscout data”"
          )
        : "“Start with a blank slate”",
    },
  ];
}

const units = ({ asker }: StepReader) => ({
  asks: "Glucose units and time",
  answer: voice(
    asker,
    "The unit that the app or the meter shows, and your time zone.",
    `The unit that the app or the meter shows, and ${asker.name}'s time zone.`,
    "The unit that the app or the meter shows, and their time zone."
  ),
});

const ONLY_NIGHTSCOUT = () =>
  "Connect only Nightscout in the setup. The apps move later, in the order of this plan.";

/** Back to the setup, which the person has open. */
const OPEN_SETUP = () => ({ label: "Open my site", path: "/setup", setup: "go-on" }) as const;

const setupBody = ({ carries, forSetup }: StepReader) => [
  carries
    ? "Your new site asks some questions. It asks some of this again, because the button brings only the names of products."
    : forSetup
      ? "Your new site asks some questions. It asks some of this again, because Nocturne does not know your answers from this guide."
      : "Your new site asks some questions. It asks some of this again, because the guide does not send your answers.",
  "Keep this page open, and come back to it for each answer.",
];

/** The help for the long step in Nocturne: it asks first where the person stopped. */
function setupStops(
  product: Pick<Product, "id" | "name"> | undefined,
  { carries, site }: StepReader,
  moves: boolean
): StepText["stops"] {
  return [
    {
      where: "At the account or the sign-in",
      fixes: [
        SIGN_IN_AGAIN(),
        {
          problem: "I closed the page before the questions",
          fix: site ? `Open ${site} again.` : "Open the address of your site again.",
        },
      ],
    },
    ...(product
      ? [
          {
            where: moves ? "At the address of Nightscout" : "At the data source",
            fixes: moves
              ? [
                  {
                    problem: "Nocturne does not accept the address or the secret",
                    fix: "Copy the address from the browser while Nightscout is open. Then enter the API secret again.",
                  },
                ]
              : [
                  {
                    problem: `I cannot find ${product.name}`,
                    fix: carries
                      ? "Nocturne has the lists “From your plan”, “Cloud services” and “Phone apps”. Look in each of them."
                      : "Nocturne has two lists: “Cloud services” and “Phone apps”. Look in both.",
                  },
                  {
                    problem: "Nocturne does not accept the sign-in",
                    fix: signInFix(product),
                  },
                ],
          },
        ]
      : []),
    {
      where: "I left the setup before the end",
      fixes: [
        {
          problem: "The questions are gone",
          fix: "You can connect the data on this page.",
          action: moves
            ? { label: "Open Move from Nightscout", path: "/settings/migration" as const }
            : { label: "Open Connect data", path: "/setup/connect-data" as const },
        },
      ],
    },
    {
      where: "At the end, but I see no reading",
      fixes: [
        {
          problem: "The dashboard is empty",
          fix: "The first reading comes after the first sync. Continue here. The next part waits for it.",
        },
      ],
    },
  ];
}

const calmSetup = () => "Your site keeps what you already saved.";

const isLate = ({ product }: PlanStep) => product !== undefined && productOf(product).late;

/** Only a number with the correct time shows that the connection works now. */
function seesReading(id: string, name: string): string {
  if (id === "nightscout") {
    return "The same number and time on both sites, or numbers that are a few minutes apart.";
  }
  const known = PRODUCTS.find((other) => other.id === id);
  if (known?.late) return "A glucose number in Nocturne. It can be some hours old.";
  const app = known?.role === "app" ? name : "the app of the sensor";
  return `The same glucose number and time as in ${app}, or a number that is a few minutes apart.`;
}

const TESTED = () => "The words “The test alert arrived. Alerts are set up.”";
const testFixes = (): Fix[] => [
  {
    problem: "The test alert did not arrive",
    fix: "Select “No” or “It did not arrive” in Nocturne. It then shows a list of things to check. Send another test after that.",
  },
];

/** Nightscout Uploader has one field for the key and the address. */
const uploaderAddress = (site: string) => `https://KEY@${new URL(site).host}/api/v1`;
const EXAMPLE_SITE = "https://home.example.com";

/** Where an app has the address and the key of a site, in the words of the app. */
function whereInApp(
  { id, name }: Pick<Product, "id" | "name">,
  sends: boolean,
  reader: StepReader,
  key: string
): string[] {
  const site = siteWords(reader);
  switch (id) {
    case "nightscout-uploader":
      return [
        `In the settings of ${name}, open “API Upload (REST)” and turn on “Enabled”.`,
        reader.site
          ? `Enter the key and the address as “Base URL”, in one line: ${uploaderAddress(reader.site)}. Write ${key} in the place of KEY.`
          : `Enter the key and the address as “Base URL”, in one line. For example: ${uploaderAddress(EXAMPLE_SITE)}. Write ${key} in the place of KEY, and the address of your Nocturne site in the place of home.example.com.`,
      ];
    case "aaps":
      return [
        `Enter ${site} and the key in NSClient V3 of AAPS. Open Config Builder, then Synchronization, and select NSClient V3. In its settings, the address is the Nightscout URL, and the key is the NS access token.`,
      ];
    case "loopfollow":
      return [
        `In the first setup of LoopFollow, enter ${site} as Site URL, and select Continue.`,
        "If LoopFollow shows “Add a token”, select “I have a token”, and enter the token.",
        "If it does not, or if LoopFollow is already in use, open Menu, then Settings, and select Nightscout. Enter the same address as URL, and the token as Access Token.",
        "With an older Nocturne, LoopFollow says “OK” or “Connected” also when the token is missing. So open Home, and make sure that it shows a glucose number.",
      ];
    case "xdrip4ios":
    case "zukka":
      return [
        `Enter ${site} and ${key} in ${name}. Open Settings, then Sharing and Services, and then Nightscout, and turn on Enable. The address is the URL, and ${key} is the Token.`,
        ...(sends
          ? ["Then open Data Source in the settings, and turn on Upload to Nightscout."]
          : []),
      ];
    default:
      return [
        `Enter ${site} and ${key} in the Nightscout settings of ${name}. Use ${key} as the API secret or the token.`,
      ];
  }
}

const RESTART = () => "After you save the values in Nocturne, restart the Nocturne web service.";
const isChat = (id: string) => CHAT_APPS.some((app) => app === id);

const OPEN_INTEGRATIONS = () =>
  ({ label: "Open the integrations", path: "/settings/admin?tab=integrations" }) as const;
const SELECT_CHAT = (): QuestionAction => ({ label: "Select a chat app", question: "chat" });
const OPEN_CHAT_ACCOUNTS = () =>
  ({ label: "Open the chat accounts", path: "/settings/integrations/chat" }) as const;

const OLD_NUMBER = () =>
  "Nightscout gets no new data from an app that you move. A person who still looks at it then sees an old number, and gets no alarm from it.";
const COUNTS_TWICE = () =>
  "If a pump or an app also records the carbs, leave “Count meals as carbs” off. With it on, a meal can count two times.";

const inviteFixes = (): Fix[] => [
  {
    problem: "The link does not work for them",
    fix: "An invite stops after some days. Create a new one and send it again.",
  },
  SIGN_IN_AGAIN(),
];

const TEXTS: Readonly<Record<Exclude<StepKind, InstallStepKind>, (about: About) => StepText>> = {
  prepare: (about) => prepare(about.step.need, about),

  "sign-up-provider": () => ({
    title: "Select a provider and sign up",
    body: [
      "A provider runs Nocturne for you and stores the data. The page lists the providers.",
      "Read the price and the terms of the provider before you sign up.",
    ],
    device: "here",
    action: { label: "See the providers", href: "/docs/managed-service" },
    sees: "Your own Nocturne site, with an address that you can open.",
    fixes: [
      {
        problem: "I do not want to use a provider",
        fix: "You can run Nocturne on your own server. Change your answer in My plan.",
      },
    ],
  }),
  "open-site": ({ reader }) => ({
    title: "Open your site and create your account",
    body: [
      ...(reader.hosting === "self-hosted"
        ? [
            "Do this now. The first person who opens a new site can create the owner account.",
            reader.site
              ? `Your site is at ${reader.site}, the domain that you selected for your server.`
              : "The address is the domain that you selected for your server.",
          ]
        : [
            reader.site
              ? `Your site is at ${reader.site}.`
              : "The provider gives you the address of your site when you sign up.",
            "The first account is the owner of the site.",
          ]),
      ...(reader.asker.self
        ? []
        : ["Use your own phone or computer. A passkey belongs to the device that makes it."]),
      ...(reader.carries
        ? [
            "The button also brings your plan to the site. Nocturne asks you before it uses the plan.",
          ]
        : []),
      ...(reader.forSetup && reader.moves ? [ONLY_NIGHTSCOUT()] : []),
    ],
    device: "here",
    // The first screens of a new server, before the setup of the site.
    asked:
      reader.hosting === "self-hosted"
        ? [
            {
              asks: "Name your instance",
              answer:
                "Slug: a short name in small letters, such as “home”. Instance name: any name. You can change the name at any time.",
              permanent: "You cannot change the slug later.",
            },
            {
              asks: "Create your account",
              answer:
                "Your name, a username, and “Create account with passkey”. A passkey is the unlock of your phone or computer.",
            },
            {
              asks: "Recovery codes",
              answer: "Save them in a password manager. You see them only one time.",
            },
          ]
        : undefined,
    site: true,
    action: { label: "Open my site", path: "/setup", setup: "start" },
    sees: reader.carries
      ? "Your new site, with the question “Use the plan from your link?” or “Who is Nocturne for?”"
      : "Your new site, with the question “Who is Nocturne for?”",
    fixes: [
      {
        problem: "I see a message about a passkey",
        fix: "A passkey is the unlock of your phone or computer, such as your face or a PIN. Follow the message on the screen.",
      },
      {
        problem: "The site does not open",
        fix:
          reader.hosting === "self-hosted"
            ? `Make sure that ${reader.site ?? "the address"} is correct, that the domain points to your server, and that ports 80 and 443 are open. A new site can need some minutes.`
            : `Make sure that ${reader.site ?? "the address"} is correct. A new site can need some minutes.`,
      },
      ...(reader.hosting === "self-hosted"
        ? [
            {
              problem: "Someone else created the owner account",
              fix: "Do not enter data in that site. Get help from a person below.",
            },
          ]
        : []),
    ],
  }),
  "connect-in-setup": ({ product, reader }) => {
    const { id, name } = inNocturne(product);
    const isApp = isUploader(id);
    const scans = isApp && productOf(id).steps.includes("scan-code");
    return {
      title: "Go through the setup in Nocturne",
      body: setupBody(reader),
      device: "here",
      asked: [
        ...firstAnswers(reader, false),
        units(reader),
        {
          asks: "Connect a data source",
          answer: reader.carries
            ? `${name}, below “From your plan”`
            : isApp
              ? [`${name}, below “Phone apps”`, ...notListed(product)].join(". ")
              : `${name}, below “Cloud services”`,
        },
        ...(isApp
          ? []
          : [
              {
                asks: "Configure your connection",
                answer:
                  id === "carelink"
                    ? "The region of the account. Select “Connect CareLink”, and sign in on the page that opens."
                    : [`The ${name} sign-in that you prepared.`, serverText(id)]
                        .filter(Boolean)
                        .join(" "),
              },
              { asks: "You are in.", answer: "“Continue setting up”" },
            ]),
      ],
      action: OPEN_SETUP(),
      sees: isApp
        ? scans
          ? `A QR code for ${name}. Keep that page open, and come back here.`
          : "“Nocturne URL” and “API key”, each with a button to copy it. Keep that page open, and come back here."
        : "The words “You are in.” Select “Continue setting up”, and then come back here.",
      calm: calmSetup(),
      fixes: [],
      stops: setupStops(inNocturne(product), reader, false),
    };
  },
  "connect-nightscout-in-setup": ({ product, reader }) => ({
    title: "Go through the setup in Nocturne",
    body: [
      ...setupBody(reader),
      ...(reader.forSetup ? [ONLY_NIGHTSCOUT()] : []),
      "Nocturne only reads from Nightscout. It does not change the data there.",
    ],
    device: "here",
    asked: [
      ...firstAnswers(reader, true),
      {
        asks: "Point us at your Nightscout",
        answer: "The address, and the API secret if the site needs it. Then “Start import”.",
      },
      units(reader),
      {
        asks: voice(
          reader.asker,
          "Bringing your history across",
          `Bringing ${reader.asker.name}'s history across`,
          "Bringing the history across"
        ),
        answer:
          "Wait. When the recent data is there, the dashboard opens by itself. The older data continues on the server.",
      },
    ],
    action: OPEN_SETUP(),
    sees: "The dashboard of Nocturne, or a last screen with “Continue setting up”. Then come back here.",
    calm: "Nightscout works as before.",
    fixes: [],
    stops: setupStops(product, { ...reader, carries: false }, true),
  }),
  "skip-source-in-setup": ({ reader }) => ({
    title: "Go through the setup in Nocturne",
    body: setupBody(reader),
    device: "here",
    asked: [
      ...firstAnswers(reader, false),
      units(reader),
      { asks: "Connect a data source", answer: "“Skip for now”" },
      { asks: "You are in.", answer: "“Continue setting up”" },
    ],
    action: OPEN_SETUP(),
    sees: "The words “You are in.” Select “Continue setting up”, and then come back here.",
    calm: calmSetup(),
    fixes: [],
    stops: setupStops(undefined, reader, false),
  }),
  "finish-first-run": ({ product: { id, name } }) => ({
    title: "Finish the setup in Nocturne",
    body: waitsForever(id)
      ? [
          `Go back to the page that you kept open. It continues to say “Waiting for data” when the data from ${name} arrives.`,
          "Select “Back to data sources”, and then “Skip for now”. Then select “Continue setting up”.",
          "Nocturne can say that no data source is connected. That is not correct, because the connection stays.",
        ]
      : [
          `Go back to the page that you kept open. It waits for the first data from ${name}.`,
          RELEASE_KNOWS_GUIDE
            ? "When it says “Receiving data”, select “Continue to the last step”. Then select “Continue setting up”."
            : "When it says “Receiving data”, select “Continue to dashboard”. Then select “Continue setting up”.",
        ],
    device: "here",
    action: OPEN_SETUP(),
    sees: "The words “You are in.”, and then a list of more things to set up.",
    fixes: [
      ...(waitsForever(id)
        ? []
        : [
            {
              problem: "It still says “Waiting for data”",
              fix: `Open ${name} on the phone. The first data can need some minutes.`,
            },
          ]),
      {
        problem: "The button opens the first question again",
        fix: "Close that tab, and look for the tab that you kept open.",
      },
      {
        problem: "I closed the page",
        fix: "Open your site again, and give the same answers.",
      },
    ],
  }),

  "check-glucose": ({ step, product: { id, name } }) => ({
    title: "Look for the first reading",
    body: [
      ...(id === "nightscout"
        ? ["Open Nocturne and Nightscout, and compare the glucose number and its time."]
        : ["Open Nocturne, and look for a glucose number."]),
      "It can need some minutes. You can close this page and look again later.",
    ],
    device: "here",
    picture: { kind: "reading" },
    action: { label: "Open my Nocturne", path: "/" },
    sees: seesReading(id, name),
    fixes: [
      {
        problem: "There is no number",
        fix: `Make sure that ${name} shows a number now. Then look at its connection in Nocturne.`,
        action: { label: "Open Connectors & apps", ...CONNECTORS },
      },
      {
        problem: "The number is old, or it is a different one",
        fix: isLate(step)
          ? "This data arrives late. Use the app of the sensor for the glucose of now."
          : "Do not use that number. Use the app of the sensor. Then look at the connection in Nocturne.",
        action: { label: "Open Connectors & apps", ...CONNECTORS },
      },
    ],
  }),
  "enter-meter-value": () => ({
    title: "Enter the last value of the meter",
    body: [
      "Nocturne cannot read a meter by itself, so you enter each value. You do not need a new measurement.",
      "In the Treatment log, select Add treatment, and then BG check.",
    ],
    device: "here",
    action: { label: "Open the Treatment log", path: "/reports/treatments" },
    sees: "The value in the list, with its time.",
    fixes: [
      {
        problem: "The value is not in the list",
        fix: "Make sure that you saved it, and that its date is in the period of the list.",
      },
    ],
  }),

  "connect-nightscout": ({ product: { name } }) => ({
    title: "Connect Nocturne to Nightscout",
    body: [
      "Enter the address of Nightscout and its API secret, and turn the connection on. Do not change the apps yet.",
      "Leave write-back off. Nocturne then only reads from Nightscout.",
    ],
    device: "here",
    action: { label: `Open ${name} in Nocturne`, path: "/settings/connectors/nightscout" },
    sees: "The word Active beside Nightscout.",
    calm: "Nightscout works as before.",
    fixes: [
      {
        problem: "Nocturne does not accept the address or the secret",
        fix: "Copy the address from the browser while Nightscout is open. Then enter the API secret again.",
      },
    ],
  }),
  "import-history": () => ({
    title: "Import the history from Nightscout",
    body: [
      "The import only reads from Nightscout. It runs on the server, so you can close the page.",
    ],
    device: "here",
    action: { label: "Open Move from Nightscout", path: "/settings/migration" },
    sees: "The import on the History tab, with its result.",
    fixes: [
      {
        problem: "The import takes a long time",
        fix: "A long history needs more time. You can continue with the guide.",
      },
    ],
  }),
  "compare-days": () => ({
    title: "Compare some days that you know",
    body: ["Open the same days in Nocturne and in Nightscout."],
    device: "here",
    action: { label: "Open Move from Nightscout", path: "/settings/migration" },
    sees: "The same glucose, insulin and carbs on both sites.",
    fixes: [
      {
        problem: "Something is missing in Nocturne",
        fix: "Look at the result of the import on the History tab. You can import again with a date range.",
      },
    ],
  }),

  "add-connector": ({ product: known }) => ({
    title: `Find ${known.name} in Nocturne`,
    body: [
      "The page lists what Nocturne can connect. Select Add a connection, and then “A cloud account”.",
    ],
    device: "here",
    picture: { kind: "screenshot", id: "connections-add-cloud" },
    action: { label: "Open Connectors & apps", ...CONNECTORS },
    sees: `The page of ${known.name}.`,
    fixes: [NO_CONNECTION(), SIGN_IN_AGAIN()],
  }),
  "enter-account": ({ step, product, reader }) => {
    const { id, name } = product;
    const signsInThere = id === "carelink";
    const asks = accountText(product);
    return {
      title: signsInThere ? "Connect CareLink" : asks.title,
      body: signsInThere
        ? [
            "Select the region of the account, and then “Connect CareLink”. You sign in on the page of CareLink, so Nocturne does not get the password.",
            ...leaveOffText(step, reader),
          ]
        : [
            ...(asks.where ? [asks.where] : []),
            asks.body,
            ...leaveOffText(step, reader),
            [serverText(id), "Then save it."].filter(Boolean).join(" "),
          ],
      onPaper: leaveOffText(step, reader),
      device: "here",
      picture:
        id === "dexcom" ? { kind: "screenshot", id: "connector-dexcom-credentials" } : undefined,
      action: connectorAction(product),
      sees: signsInThere
        ? "The page of CareLink in Nocturne, with the account."
        : `The data that you saved, on the page of ${name}.`,
      fixes: [
        {
          problem: "Nocturne does not accept it",
          fix: asks.fix,
        },
      ],
    };
  },
  "turn-on-connector": ({ product }) => ({
    title: `Turn ${product.name} on`,
    body: ["The switch is on the same page."],
    device: "here",
    picture:
      product.id === "dexcom" ? { kind: "screenshot", id: "connector-dexcom-enabled" } : undefined,
    action: connectorAction(product),
    sees: "The switch is on.",
    fixes: [
      {
        problem: "I cannot turn it on",
        fix: "Go back one step, and save the data of the account again.",
      },
    ],
  }),
  "turn-on-cgm-backfill": () => ({
    title: "Turn on the glucose of Glooko",
    body: [
      "In the settings of the Glooko connector, open Advanced and turn on Include CGM backfill.",
    ],
    device: "here",
    action: { label: "Open Glooko in Nocturne", path: "/settings/connectors/glooko" },
    sees: "Include CGM backfill is on.",
    fixes: [NO_CONNECTION()],
  }),
  "copy-mylife-history": () => ({
    title: "Copy the history of MyLife Cloud",
    body: [
      "MyLife Cloud ends, and you cannot get its history after that.",
      "Add the MyLife connector, and use Fill in missing history.",
    ],
    device: "here",
    action: { label: "Open MyLife in Nocturne", path: "/settings/connectors/mylife" },
    sees: "The older records in Nocturne.",
    fixes: [
      {
        problem: "MyLife Cloud does not answer",
        fix: "Try again later. Do not wait too long, because the service ends.",
      },
    ],
  }),
  "request-export": ({ product: { name } }) => ({
    title: `Request an export from ${name}`,
    body: [
      "An export is a file with all the data. Sign in on the page of Oura, and request a data export.",
      "Oura can need some hours to make it. Until the file is ready, select “Leave this part for later”.",
    ],
    device: "here",
    action: {
      label: "Open the export page of Oura",
      href: "https://membership.ouraring.com/data-export",
    },
    sees: "A file that you can download. Its name ends with .zip.",
    fixes: [NO_CONNECTION()],
  }),
  "import-file": ({ product }) => ({
    title: `Import the file from ${product.name}`,
    body: [
      "Download the ZIP file, and do not unpack it. Then open Oura in Nocturne, select the file, and select “Import”.",
    ],
    device: "here",
    action: connectorAction(product),
    sees: "The words “Import complete”.",
    fixes: [
      {
        problem: "The import stopped before the end",
        fix: "Import the same file again. Nocturne keeps what it has, and does not add it two times.",
      },
      NO_CONNECTION(),
    ],
  }),
  "connect-google": () => ({
    title: "Connect Google Health",
    body: [
      "Select “Connect Google Health”. Select the Google account, and allow Nocturne to read the data.",
      "Then select the data that you want in Nocturne, and “Save selection and import”.",
      COUNTS_TWICE(),
    ],
    onPaper: [COUNTS_TWICE()],
    device: "here",
    action: { label: "Open Google Health in Nocturne", path: "/settings/connectors/google-health" },
    sees: "Google Health is connected.",
    fixes: [
      {
        problem: "Google Health is not there",
        fix: "The server must have it turned on. Ask your provider, or set it up on your own server.",
      },
    ],
  }),

  "add-home-assistant-repository": () => ({
    title: "Add the Nocturne repository to Home Assistant",
    body: [
      "Home Assistant gets Nocturne from this address on GitHub. The version of Home Assistant decides where you add it.",
      "To see the version, open Settings, and then About, in Home Assistant.",
    ],
    device: "here",
    copies: { label: "The Nocturne repository", text: HOME_ASSISTANT.repository },
    ways: [
      {
        title: `Version ${HOME_ASSISTANT.marketplaceFrom} or later`,
        body: [
          "This needs a GitHub account. If it is not connected, the Marketplace tells you to connect it. You can make a free account at github.com.",
          "In Home Assistant, open Settings, and then Marketplace. The first time, it shows a warning. Read it and accept it.",
          `In the upper-right corner, select “${HOME_ASSISTANT.marketplace.add}”. Paste the address in “${HOME_ASSISTANT.marketplace.field}”, and select “Add”.`,
        ],
      },
      {
        title: `Version ${HOME_ASSISTANT.hacsUntil} or older`,
        body: [
          `In HACS, select the three dots in the top right corner, and then “${HOME_ASSISTANT.hacs.add}”. Paste the address, select the type “Integration”, and select “ADD”.`,
          "If you do not have HACS, install it first.",
        ],
        action: { label: "Open hacs.xyz", href: "https://hacs.xyz" },
      },
    ],
    sees: "Nocturne in the list of the Marketplace or of HACS.",
    fixes: [
      {
        problem: "Settings has no Marketplace",
        fix: `Only an administrator of Home Assistant sees it, so sign in as one. A version before ${HOME_ASSISTANT.marketplaceFrom} does not have it. Then use HACS, or update Home Assistant.`,
      },
      {
        problem: "I had HACS before, and it is gone",
        fix: `HACS moved into the Marketplace when Home Assistant got version ${HOME_ASSISTANT.marketplaceFrom}, with the repositories that you added. You cannot install HACS on this version, and you do not need it.`,
      },
      {
        problem: "The Marketplace wants a connection to GitHub",
        fix: "It needs a GitHub account to add Nocturne and to find its updates. A free account is sufficient. The connection cannot see private repositories, and it cannot change anything.",
      },
      {
        problem: "It says that the repository is there already",
        fix: "Then this step is done. Continue with the next one.",
      },
      {
        problem: "It wants to know the type",
        fix: "Select “Integration” as the type, and then select “Add” again.",
      },
    ],
  }),
  "install-in-home-assistant": () => ({
    title: "Install Nocturne in Home Assistant",
    body: ["Do this in the same place where you added the repository."],
    device: "here",
    ways: [
      {
        title: "In the Marketplace",
        body: [
          `Open the page of Nocturne. Select “${HOME_ASSISTANT.marketplace.install}”, and then “${HOME_ASSISTANT.marketplace.install}” again in the box that opens.`,
          "The setup of Nocturne then opens by itself. Keep it open, and continue here.",
        ],
      },
      {
        title: "In HACS",
        body: [
          "Find Nocturne and download it. Then restart Home Assistant.",
          "Automations do not run until Home Assistant is on again.",
        ],
      },
    ],
    sees: "The setup “Connect to Nocturne”. With HACS, Home Assistant works again after the restart.",
    fixes: [
      {
        problem: "I cannot find Nocturne",
        fix: "Go back one step, and add the repository again.",
      },
      {
        problem: "The Marketplace does not install it",
        fix: "Accept the warning that the Marketplace shows the first time. Before that, it installs nothing.",
      },
      {
        problem: "The setup does not open",
        fix: "Look in Settings, then System, then Repairs. If a restart is necessary, a repair there says so and can do it. Automations do not run during the restart. If there is no repair, continue with the next step.",
      },
      {
        problem: "Home Assistant does not come back after a restart",
        fix: "A restart can need some minutes. Then load the page again.",
      },
    ],
  }),
  "connect-home-assistant": ({ reader }) => ({
    title: "Connect Home Assistant to Nocturne",
    body: [
      "Home Assistant asks two questions, and then opens a page of Nocturne.",
      "If the setup of Nocturne is open, use it. If not, go to Settings, then Devices & services, and add an integration. Search for Nocturne and select it.",
    ],
    device: "here",
    site: true,
    askedBy: "Home Assistant",
    asked: [
      { asks: "Instance URL", answer: reader.site ?? "The address of your Nocturne site." },
      {
        asks: "Glucose units",
        answer: "“Same as Nocturne”. You can also select “mg/dL” or “mmol/L”.",
      },
      { asks: "The page of Nocturne that opens", answer: "Sign in, and select “Approve”." },
    ],
    sees: "Nocturne in the list of integrations in Home Assistant.",
    fixes: [
      {
        problem: "I closed the setup",
        fix: "Go to Settings, then Devices & services, and add an integration. Search for Nocturne and select it.",
      },
      {
        problem: "Nocturne is not in the search",
        fix: "Look in Settings, then System, then Repairs. If a restart is necessary, a repair there can do it. With HACS, restart Home Assistant. Then search again.",
      },
      {
        problem: "Home Assistant cannot connect to Nocturne",
        fix: `Open ${reader.site ?? "your Nocturne site"} in the browser. If it opens, copy the address again.`,
      },
      {
        problem: "A message is about an external URL",
        fix: "Nocturne must know the way back to Home Assistant. Set an external URL in Home Assistant, or turn on My Home Assistant. Then try again.",
      },
      {
        problem: "The unit of Nocturne could not be read",
        fix: "Continue with the setup. When Home Assistant can read the unit and it is different, a message appears in its repairs, and you decide.",
      },
    ],
  }),
  "check-home-assistant": () => ({
    title: "Look at the glucose in Home Assistant",
    body: [
      "Open Nocturne in the list of integrations. “Current Glucose” has the number and its unit.",
      "“Active Basal Rate” and “Pump Reservoir” can be unavailable, also when the other values work. Look at the pump or its app for them.",
      "Home Assistant does not replace the alarms of the devices.",
    ],
    device: "here",
    sees: "The same glucose number and unit as in Nocturne, or a number that is a few minutes apart.",
    fixes: [
      {
        problem: "All values are unavailable",
        fix: "Make sure that Nocturne shows a glucose number now. Then look at Nocturne in Home Assistant. It can ask you to sign in again.",
        action: { label: "Open my Nocturne", path: "/" },
      },
      {
        problem: "I want a different unit, or the unit is not the one of my site",
        fix: "An older Nocturne can report the wrong unit. Go to Settings, then Devices & services, then Nocturne, then Configure. Set “Glucose units” to “mg/dL” or “mmol/L”. Check the automations first. A limit such as 70 means something else in mmol/L.",
      },
      {
        problem: "Home Assistant says that Nocturne shows a different unit",
        fix: "Nocturne and Home Assistant use different units. Home Assistant keeps its unit until you decide, so that the automations keep working. In Configure, select “Same as Nocturne” to change it, or select the unit that you have now to keep it. Check the automations first.",
      },
      {
        problem: "The graph has wrong numbers after a change of the unit",
        fix: "The history graph shows older points with their old numbers for up to 10 days, or longer if Home Assistant keeps more history. Do not use those points.",
      },
      {
        problem: "Home Assistant refuses a glucose value that I log",
        fix: "The action nocturne.log_glucose takes 20 to 600 mg/dL, or 1.1 to 33.3 mmol/L. Without a unit, it reads the value as mg/dL.",
      },
    ],
  }),

  "create-app-token": ({ product: known }) => ({
    title: `Create a token for ${known.name}`,
    body: [
      ...notListed(known),
      "Select “Create API token”. A token is a password for one app. Nocturne shows it one time, so keep the page open.",
      "Use one token for each app and phone. Then you can stop one and keep the others.",
    ],
    device: "here",
    action: setupAction(known),
    sees: "“Nocturne URL” and the token, each with a button to copy it.",
    fixes: [LOST_TOKEN()],
  }),
  "create-read-token": ({ product: { id, name } }) =>
    id === "nocturneremote"
      ? otherSiteToken()
      : {
          ...tokenStep(isTokenAppId(id) ? id : undefined, name),
          title: `Create a token for ${name} that can only read`,
        },
  "enter-site-in-app": ({ step, product: { id, name }, inSetup, reader }) => {
    const sends = step.product !== undefined && productOf(step.product).role === "app";
    const key = inSetup ? "the API key" : "the token";
    return {
      title: `Enter your Nocturne site in ${name}`,
      body: [
        ...whereInApp({ id, name }, sends, reader, key),
        ...(sends
          ? [
              id === "nightscout-uploader"
                ? "Change only these settings. Do not change a therapy setting."
                : `This changes only the address and the key in the Nightscout settings of ${name}. Do not change a therapy setting.`,
            ]
          : []),
      ],
      onPaper: id === "nightscout-uploader" ? whereInApp({ id, name }, sends, reader, key) : [],
      device: sends ? "wearer" : "viewer",
      site: true,
      copies:
        id === "nightscout-uploader" && reader.site
          ? {
              label: "The Base URL, before you write the key",
              text: uploaderAddress(reader.site),
            }
          : undefined,
      sees: sends
        ? id === "nightscout-uploader"
          ? `${name} accepts the Base URL, and shows no error.`
          : `${name} accepts both, and shows no error.`
        : `A glucose number in ${name}.`,
      calm:
        sends && reader.moves
          ? "The therapy settings did not change. You can enter the old address and secret again at any time."
          : undefined,
      fixes: [
        {
          problem:
            id === "loopfollow"
              ? "LoopFollow still says that the site needs a token"
              : `${name} says that the secret or the token is wrong`,
          fix: "Copy it again. Make sure that there is no space before or after it.",
        },
        ...(id === "loopfollow"
          ? [
              {
                problem: "LoopFollow shows no glucose",
                fix: "Open Menu, then Settings, and select Nightscout. Copy the token to Access Token again. Make sure that there is no space before or after it.",
              },
            ]
          : []),
        {
          problem: "I cannot find the Nightscout settings",
          fix: `They can have a different place in some versions. The documentation of ${name} shows it.`,
        },
      ],
    };
  },
  "scan-code": ({ product: known, inSetup }) => ({
    title: `Scan the code with the phone that has ${known.name}`,
    body: [
      inSetup
        ? "Nocturne shows a QR code on the page that you kept open."
        : `Open ${known.name} in Nocturne. It shows a QR code.`,
      known.id === "rockit"
        ? "In Rockit, open Uploads and select Add an upload. Select Scan a QR code instead, and then scan the code."
        : `Scan it with the camera of the phone. It opens ${known.name}.`,
      `${known.name} then shows a code of 8 characters. Enter that code in Nocturne.`,
    ],
    device: known.id === "prelude" ? "viewer" : "wearer",
    action: inSetup ? undefined : setupAction(known),
    sees: `Nocturne says that ${known.name} is connected.`,
    fixes: [
      {
        problem: `${known.name} does not open`,
        fix: `Make sure that ${known.name} is on that phone and has its latest version. Then scan again.`,
      },
    ],
  }),
  "check-active": ({ product, reader }) => {
    const { name } = product;
    const doubt = doubtWithoutPhone(product.id, reader);
    const listed = nameInList(product);
    const onPhone = product.role === "app";
    return {
      title: `Make sure that ${name} reaches Nocturne`,
      body: [
        `Find ${listed} in the list of connections. The first data can need some minutes.`,
        ...(product.id === "nightscout-uploader"
          ? [`Nocturne shows the readings of ${name} with the name ${listed}.`]
          : []),
        ...(product.id === "myfitnesspal"
          ? [
              "Nocturne offers to add the food to carbs that it already has. The food does not add carbs by itself.",
            ]
          : []),
        ...doubt,
      ],
      device: "here",
      action: { label: "Open Connectors & apps", ...CONNECTORS },
      sees: `The word Active beside ${listed}.`,
      fixes: [
        {
          problem: `${name} is not Active`,
          fix:
            doubt.length > 0
              ? `Look at its sign-in in Nocturne. If that is correct, do not wait for the data. Go back to your plan and continue with another part.`
              : isMoreSource(product.id) && !onPhone
                ? `Look at the page of ${name} in Nocturne. Make sure that what you entered is correct. Then look again.`
                : `Open ${name} on its phone, or look at its sign-in in Nocturne. Then look again.`,
        },
      ],
    };
  },

  "keep-device-alarms": ({ reader }) => ({
    title: "Keep the device alarms on",
    body: [
      `Nocturne does not replace the alarms of ${alarmSources(reader)}. An alert from Nocturne can be late or missing.`,
      "Do not turn off an alarm because you use Nocturne.",
    ],
    device: "alarms",
    sees: alarmsOn(reader),
    fixes: [
      {
        problem: "I turned an alarm off",
        fix: "Turn it on again in the app or on the device. If you are not sure which alarms are necessary, ask the care team.",
      },
    ],
  }),
  "make-alert-rule": ({ reader: { who } }) => ({
    title: "Set up the alerts and test them",
    body: [
      "Nocturne suggests some alerts. Set them to what you agreed with the care team.",
      who === "caregiver"
        ? "An alert in the browser shows only while Nocturne is open. That is not sufficient for a caregiver, so select “Send somewhere else” and add email or a chat app."
        : "An alert in the browser shows only while Nocturne is open. To get alerts at night, select “Send somewhere else”.",
      "Then select “Send a test alert”. The first test also saves the alerts. When it arrives, select “Yes”, or select where it arrived and then “Confirm”.",
    ],
    device: "here",
    action: { label: "Open the alert setup", path: "/setup/alerts" },
    ...(who === "caregiver" ? { needs: SELECT_CHAT() } : {}),
    sees: TESTED(),
    fixes: [
      ...testFixes(),
      ...(who === "caregiver"
        ? [
            {
              problem: "I have no channel that works while Nocturne is closed",
              fix: "Email is one, and the page “Email alerts” of the docs says how to set it up. A chat app is one too. Select an app, and the plan shows how to set it up before this step.",
              action: SELECT_CHAT(),
            },
          ]
        : []),
      {
        problem: "The page does not open",
        fix: "Only the owner of the site can open this setup. You can make a rule in Alerts.",
        action: { label: "Open Alerts", path: "/alerts" },
      },
    ],
  }),
  "add-channel-without-relay": ({ product: { name }, reader: { who } }) => ({
    title: "Add a second way to get urgent alerts",
    body: [
      `${name}, its bot or Nocturne Relay can stop. An urgent low must then reach you in another way, so add that way first.`,
      who === "caregiver"
        ? `Set up one of the two below on your server. When you set up the alerts, add it before ${name}.`
        : "In Alerts, open the alert for the urgent low. Select “Add channel”, add one of the two below, and save. Then select “Send a test alert”.",
      "In-app is not such a way, because it wakes nobody. It shows only while Nocturne is open.",
      ...(who === "caregiver"
        ? []
        : ["Nocturne does not warn you when In-app is the only channel beside Nocturne Relay."]),
    ],
    device: "here",
    ways: [
      {
        title: "Email",
        body: [
          "The server sends email through Resend. You make an account there, and enter its key and the address of the sender in the integrations of Nocturne.",
          "If email is set up already, you do not need the guide.",
        ],
        action: { label: "Open the email guide", href: "/docs/alerts/email" },
      },
      {
        title: "Your own bot in another chat app",
        body: [`This is a bot that your server runs itself, in an app that is not ${name}.`],
        action: { label: "Open the guide for bots", href: "/docs/bots" },
      },
    ],
    // A caregiver has no alert yet, because its test needs this channel.
    ...(who === "caregiver"
      ? {
          action: { label: "Open the alert setup", path: "/setup/alerts" } as const,
          sees: `Email, or a chat app that is not ${name}, below “Send somewhere else” and “Add channel”, without the word “Unavailable”.`,
        }
      : {
          action: { label: "Open Alerts", path: "/alerts" } as const,
          sees: `Email, or a chat app that is not ${name}, with the test alert in it.`,
        }),
    fixes: [
      {
        problem: "Email says “Unavailable”",
        fix: "Email is not set up on the server, or Nocturne did not restart after that. Look at the card “Resend (email)” in the integrations. Then restart the Nocturne web service.",
        action: OPEN_INTEGRATIONS(),
      },
      {
        problem: "I cannot set up email or another bot now",
        fix: `Leave this part for later. An alert that you tested continues to work. Keep the alarms on the devices on.`,
      },
    ],
  }),
  "add-channel": ({ product: { id, name, limits } }) => ({
    title: `Add ${name} to the alerts`,
    body: [
      `In Alerts, open the alert for the urgent low. Select “Add channel”, then “${isChat(id) ? `${name} DM` : name}”, and save.`,
      "Then select “Send a test alert” on the same page.",
      `Do the same for each other alert that you want in ${name}.`,
      ...limits.map(limitText),
    ],
    device: "here",
    picture: id === "webhook" ? { kind: "screenshot", id: "alert-rule-channels" } : undefined,
    action: { label: "Open Alerts", path: "/alerts" },
    sees: `The test alert in ${name}.`,
    fixes: [
      {
        problem: `${name} says “Unavailable”`,
        fix: `${name} is not set up on the server. Ask your provider, or set it up on your own server.`,
      },
      ...(isChat(id)
        ? [
            {
              problem: `${name} says “Not linked”`,
              fix: `Nocturne does not know your ${name} account yet. Link it first, and then add the channel.`,
              action: OPEN_CHAT_ACCOUNTS(),
            },
          ]
        : []),
      ...(id === "discord"
        ? [
            {
              problem: "Nocturne tells me to add a channel without the relay first",
              fix: "An urgent low needs that channel. Add email or your own bot in another chat app, because In-app wakes nobody. Then add Discord.",
            },
          ]
        : []),
      {
        problem: "The test alert did not arrive",
        fix: `Make sure that ${name} can show notifications on the phone that you use for it. If Nocturne names a channel that did not get the test, repair that channel. Then send another test.`,
      },
    ],
  }),
  "link-chat-account": ({ product: { id, name }, reader }) => ({
    title: `Link your ${name} account`,
    body: [
      id === "discord"
        ? "On the page, select “Link my Discord account”. If that button is not there, send /connect to the bot in Discord, and open the link that it sends."
        : `In ${name}, send /connect to the Nocturne bot. Open the link that it sends.`,
      `If the page shows “Which Nocturne instance?”, enter ${botName(reader).words}. Then select “Connect”.`,
      reader.hosting === undefined
        ? "The person or the provider that runs the server can tell you the name of the bot."
        : reader.hosting === "hosted"
          ? "Your provider can tell you the name of the bot."
          : "The bot is the one that is set up on your server.",
    ],
    site: reader.hosting === "hosted" ? true : undefined,
    device: "here",
    action: OPEN_CHAT_ACCOUNTS(),
    sees: `Your ${name} account in the list “Linked accounts”.`,
    fixes: [
      {
        problem: "The bot does not answer",
        fix: `${name} is possibly not set up on the server. Ask your provider, or look at the guide for ${name} on your own server.`,
      },
      {
        problem: "The link does not work, or it opens another site",
        fix: botName(reader).name
          ? `The link works for 10 minutes. Send this command: /connect ${botName(reader).name}`
          : `The link works for 10 minutes. Send the command again with a name after it, for example /connect myfamily. Use ${botName(reader).words}.`,
      },
    ],
  }),
  "set-up-on-server": ({ product: { id, name, role, links, relay } }) => {
    const isAlert = role === "alert";
    const own = {
      label: `Open the ${name} guide`,
      href: pages(links)[0] ?? "/docs/configuration",
    } as const;
    return {
      title: `Set up ${name} on your server`,
      body: [
        "You do this one time for all the people on the server.",
        ...(relay
          ? ["There are two ways. Select one."]
          : isAlert
            ? ["The guide says where to get each value and where to enter it in Nocturne."]
            : []),
        ...(id === "whatsapp"
          ? ["Also set up the alert template of the guide. Without it, an alert can fail at night."]
          : []),
        ...(isAlert && !relay ? [RESTART()] : []),
      ],
      device: "server",
      ...(relay
        ? {
            ways: [
              {
                title: "Your own bot",
                body: [
                  `You make an app at ${name} and enter its details in Nocturne.`,
                  RESTART(),
                  "Your server sends the alerts itself.",
                ],
                action: own,
              },
              {
                title: "Nocturne Relay",
                body: [
                  "You make no app. You connect your server to your Nocturne account, which needs a paid plan with the relay.",
                  "Each alert goes through the relay. If the relay stops, the alert goes to your fallback channels and the app. Set those channels in Alerts.",
                ],
                action: OPEN_INTEGRATIONS(),
              },
            ],
          }
        : { action: own }),
      sees: isAlert
        ? `On the page “Alerts”, open an alert and select “Add channel”. ${name} is in the list, without the word “Unavailable”.`
        : `${name} in Nocturne, where you can select it.`,
      fixes: [
        ...(isAlert
          ? [
              {
                problem: `${name} says “Unavailable”`,
                fix: `Look at ${name} in the integrations. Each value from its guide must be there, and the switch must be on. Then restart the Nocturne web service.${relay ? " With Nocturne Relay in place of your own bot, the page must say “Connected”." : ""}`,
                action: OPEN_INTEGRATIONS(),
              },
              {
                problem: `${name} says “Not linked”`,
                fix: "The server is ready. You link your account in a later step.",
              },
            ]
          : []),
        ...(id === "telegram"
          ? [
              {
                problem: "The bot does not answer",
                fix: "Telegram must know the address of your server. The last part of the guide registers it. Use the same secret token there and in Nocturne.",
              },
            ]
          : isChat(id)
            ? [
                {
                  problem: `${name} does not accept the address of the server`,
                  fix: `${name} checks the address when you save it. Save the values in Nocturne and restart it first. The server must also have an address that the internet can open.`,
                },
              ]
            : []),
        NO_CONNECTION(),
      ],
    };
  },

  "invite-member": () => ({
    title: "Create an invite for each person",
    body: [
      "Each person gets their own account. You select what the person can see and do.",
      "Send each link only to that person, and not to a group.",
    ],
    device: "here",
    picture: { kind: "screenshot", id: "sharing-invite-card" },
    action: { label: "Open Sharing & privacy", path: "/settings/members" },
    sees: "Each person in the list of members, after they accept the invite.",
    fixes: inviteFixes(),
  }),
  "create-guest-link": () => ({
    title: "Create a guest link",
    body: [
      "A guest can read the data without an account. The link works one time and stops 48 hours after you make it.",
      "Make the link shortly before the visit.",
    ],
    device: "here",
    picture: { kind: "screenshot", id: "sharing-guest-links" },
    action: { label: "Open Sharing & privacy", path: "/settings/members" },
    sees: "A guest link with a button to copy it.",
    fixes: [
      {
        problem: "The person needs access for a longer time",
        fix: "Create an invite in place of a guest link. The person then has their own account.",
      },
    ],
  }),
  "turn-on-public-link": () => ({
    title: "Turn on the public link",
    body: [
      "Anyone who has the link can open it without an account. Send it only to people that you trust.",
      "A new link shows only the blood glucose of the last 24 hours. You can change that on the same page.",
    ],
    device: "here",
    picture: { kind: "screenshot", id: "sharing-public-link-new" },
    action: { label: "Open Sharing & privacy", path: "/settings/members" },
    sees: "The link, with the list of what it shows.",
    fixes: [NO_CONNECTION()],
  }),
  "hand-over": () => ({
    title: "Make a link for the new owner",
    body: [
      "When they accept the link, Nocturne is theirs. They then choose where alerts go.",
      "The new owner can do everything that you can do, and can also remove you.",
    ],
    device: "here",
    action: { label: "Open the page to hand it over", path: "/setup/sharing" },
    sees: "The words “Waiting for them to accept.” They go away after the person accepts the link.",
    fixes: inviteFixes(),
  }),
  "make-clock": () => ({
    title: "Make a clock in Nocturne",
    body: ["A clock shows the glucose on the whole screen. You can change how it looks later."],
    device: "here",
    action: { label: "Open Clock", path: "/clock" },
    sees: "Your clock in the list.",
    fixes: [NO_CONNECTION()],
  }),
  "open-clock": () => ({
    title: "Open the clock on the other screen",
    body: [
      "On the clock, select Set up a screen. Scan the code with the device that will show the clock.",
      "The link opens without a sign-in, so give it only to people that you trust.",
    ],
    device: "bedside",
    picture: { kind: "reading" },
    sees: "A large glucose number that fills the screen.",
    fixes: [
      {
        problem: "The screen goes off",
        fix: "Touch the screen. Its toolbar says if the browser can keep the screen on. If not, change the sleep time of that device.",
      },
    ],
  }),
  "open-on-phone": ({ reader }) => ({
    title: "Open your site on the phone and sign in",
    body: [
      ...(reader.site ? [`Open ${reader.site} in the browser of the phone.`] : []),
      "If you read this on a computer, show the code and scan it with the camera of the phone.",
    ],
    device: "viewer",
    site: true,
    action: { label: "Open my Nocturne", path: "/" },
    sees: "Your Nocturne site on the phone, after you sign in.",
    fixes: [
      {
        problem: "I cannot sign in on the phone",
        fix: "A passkey can be only on the device that made it. The sign-in page lets you use a different device.",
      },
    ],
  }),
  "open-guide": ({ product }) => ({
    title: `Follow the guide for ${inSentence(product)}`,
    body: ["The guide has all the steps. Come back here when you are done."],
    device: "here",
    action: {
      label: `Open the guide for ${inSentence(product)}`,
      href: pages(product.links)[0] ?? "/docs/sharing",
    },
    sees: `The glucose in ${inSentence(product)}.`,
    fixes: [NO_CONNECTION()],
  }),

  "check-nobody-uses-nightscout": () => ({
    title: "Does anyone still look at Nightscout?",
    body: [OLD_NUMBER(), "Think of family, school, a care team, and old phones or tablets."],
    onPaper: [OLD_NUMBER()],
    device: "here",
    sees: "Nobody uses Nightscout now.",
    fixes: [],
  }),
  "check-every-app": () => ({
    title: "Make sure that nothing uses Nightscout",
    body: [
      "Each app that sent data to Nightscout must be Active in Nocturne.",
      "Each person who looks at the glucose must see it in Nocturne.",
    ],
    device: "here",
    action: { label: "Open Connectors & apps", ...CONNECTORS },
    sees: "The word Active beside each app.",
    fixes: [
      {
        problem: "An app is missing",
        fix: "Move that app first. Nightscout can stay on for as long as you want.",
      },
    ],
  }),
  "check-alerts": () => ({
    title: "Make sure that the alerts arrive",
    body: [
      "The alarms of Nightscout do not continue in Nocturne by themselves. Send another test, and tell Nocturne when it arrives.",
    ],
    device: "here",
    action: { label: "Open the alert setup", path: "/setup/alerts" },
    sees: "The new test alert, in each place that you use.",
    fixes: [
      {
        problem: "The test alert did not arrive",
        fix: "Leave Nightscout on. Repair the alert first.",
      },
    ],
  }),
  "turn-off-nightscout-connector": ({ step }) => ({
    title: "Turn the Nightscout connection off",
    body: [
      "The switch is on the page of Nightscout in Nocturne.",
      ...turnOnText(step),
      ...gapText(step),
    ],
    onPaper: [...turnOnText(step), ...gapText(step)],
    device: "here",
    action: { label: "Open Nightscout in Nocturne", path: "/settings/connectors/nightscout" },
    sees: "New readings in Nocturne, also after the connection is off.",
    calm: "Nightscout still runs. If the readings stop, turn the connection on again.",
    fixes: [
      {
        problem: "The readings stopped",
        fix: "Turn the connection on again. An app still sends to Nightscout only.",
        action: { label: "Open Nightscout in Nocturne", path: "/settings/connectors/nightscout" },
      },
    ],
  }),
  "export-nightscout": () => ({
    title: "Export the database of Nightscout",
    body: ["Keep the file. With it, you can fill a gap in the history later."],
    device: "here",
    action: { label: "Open the migration guide", href: "/docs/migrating-from-nightscout" },
    sees: "A file with the Nightscout data, in a safe place.",
    fixes: [
      {
        problem: "I do not know how to export it",
        fix: "Ask the person or the service that runs Nightscout. Leave Nightscout on until you have the file.",
      },
    ],
  }),
  "stop-nightscout": () => ({
    title: "Stop the Nightscout site",
    body: [
      "Stop it at the place where it runs. This is optional, and Nightscout can also stay on.",
    ],
    device: "here",
    action: { label: "Open the migration guide", href: "/docs/migrating-from-nightscout" },
    sees: "New readings in Nocturne, also after Nightscout stopped.",
    calm: "Keep the copy of the database.",
    fixes: [
      {
        problem: "The readings stopped",
        fix: "Start Nightscout again. An app still sends to it.",
      },
    ],
  }),
};

/** The name of what a step is about, for its device and its texts. */
export function stepProduct({ product, followerApp }: PlanStep): AboutProduct {
  if (product) return productOf(product);
  const app = matrix.followerApps().find(({ id }) => id === followerApp);
  return {
    id: app?.id ?? "nocturne",
    name: app?.name ?? "Nocturne",
    role: "view",
    links: [],
    limits: [],
  };
}

export function stepText(step: PlanStep, chapter: ChapterId, reader: StepReader): StepText {
  const about = { step, product: stepProduct(step), inSetup: chapter === "site", reader };
  const { kind, install } = step;
  if (!isInstallStep(kind)) return TEXTS[kind](about);
  if (!install) throw new Error(`${step.id} names no installation guide.`);
  return installStepText(kind, install);
}

/**
 * The first step that sets up a product in its part. Nightscout is only looked at in the parts that
 * move an app away from it, and the channel without the relay is not about the chat app.
 */
export const startsProduct = (step: PlanStep, steps: readonly PlanStep[]) =>
  step.product !== undefined &&
  step.product !== "nightscout" &&
  steps.find(
    ({ kind, product }) => product === step.product && kind !== "add-channel-without-relay"
  )?.id === step.id;

type Has = Pick<Chapter, "needs" | "limits" | "steps">;

const productsOf = (steps: readonly PlanStep[]) =>
  steps
    .flatMap(({ product }) => product ?? [])
    .filter((id, index, all) => all.indexOf(id) === index)
    .map((id) => productOf(id));

/** The limits of a chapter, each with the products that have it. A limit of the plan has none. */
export function chapterLimits({
  limits,
  steps,
  waiting = [],
}: Omit<Has, "needs"> & Partial<Pick<Chapter, "waiting">>): string[] {
  // A move from Nightscout has steps about Nightscout too.
  const about = steps.map((step) => stepProduct(step).id).filter((id) => id !== "nightscout");
  const isOne = about.length > 0 && about.every((id) => id === about[0]);
  if (isOne && waiting.length === 0) return limits.map(limitText);
  return limits.map((limit) => {
    const by = productsOf(steps).filter((known) => known.limits.includes(limit));
    const names = formatList(by.map(({ name }) => name));
    return names ? `${names}: ${limitText(limit)}` : limitText(limit);
  });
}

/** The limits to say on a step: those of the product that it starts, and first those of the plan. */
export function stepLimits(step: PlanStep, { limits, steps }: Omit<Has, "needs">): string[] {
  const ofProducts = productsOf(steps).flatMap((known) => known.limits);
  const own =
    step.product && startsProduct(step, steps) ? productOf(step.product).limits : undefined;
  const isFirst = steps[0]?.id === step.id;
  return limits
    .filter((limit) => (ofProducts.includes(limit) ? own?.includes(limit) : isFirst))
    .map(limitText);
}

export interface Needs {
  /** Missing for what the part needs itself, and when the part is about one product only. */
  readonly of?: string;
  readonly needs: readonly string[];
}

/** What a person needs for a chapter, by the product that needs it. */
export function chapterNeeds(
  { needs, steps }: Omit<Has, "limits">,
  hosting?: StepReader["hosting"]
): Needs[] {
  const products = productsOf(steps);
  const ofPart = needs.filter((need) => !products.some((known) => known.needs.includes(need)));
  return [
    { needs: ofPart.map((need) => needText(need, "Nocturne", hosting)) },
    ...products.map(({ name, needs: own }) => ({
      of: products.length > 1 ? name : undefined,
      needs: own.filter((n) => needs.includes(n)).map((need) => needText(need, name, hosting)),
    })),
  ].filter((group) => group.needs.length > 0);
}

/** What a person needs for the product that this step starts, and nothing of another one. */
export const stepNeeds = (
  step: PlanStep,
  { needs, steps }: Omit<Has, "limits">,
  hosting?: StepReader["hosting"]
): Needs[] => {
  if (!step.product || !startsProduct(step, steps)) return [];
  const own = productOf(step.product).needs.filter((need) => needs.includes(need));
  return chapterNeeds({ needs: own, steps: [step] }, hosting);
};

/** The cost, the time and the delays of an own server, on the part that installs it. */
export function chapterFacts({ steps }: Pick<Chapter, "steps">): readonly string[] | undefined {
  const guide = steps.find(({ install }) => install)?.install?.guide;
  return guide && installPlaces().find(({ id }) => suggestedGuide(id) === guide)?.facts;
}

/** Whether a part installs a server that does not have its domain name yet. */
export const needsDomain = (
  { steps }: Pick<Chapter, "steps">,
  isDone: (step: PlanStep) => boolean
): boolean => steps.some((step) => step.kind === "get-domain" && !isDone(step));

/** Why the insulin comes from an account that the person did not select. */
export function chapterReason(
  { id, steps }: Pick<Chapter, "id" | "steps">,
  { pump }: StepReader
): string | undefined {
  const from = reasonStep({ steps })?.product;
  if (id !== "insulin" || !pump || !from || productOf(from).role !== "account") return undefined;
  return `The data of the ${pump} goes to ${productOf(from).name}. Nocturne reads it there.`;
}

/** The step that the reason is about. */
export const reasonStep = ({ steps }: Pick<Chapter, "steps">): PlanStep | undefined =>
  steps.find((step) => startsProduct(step, steps));

/** Why a chapter has nothing to do now, or not all of it. It names the accounts that wait. */
export function chapterWait(
  chapter: Pick<Chapter, "status" | "waitsFor" | "waiting" | "notYet">,
  fromNightscout: boolean
): string {
  const { waiting, waitsFor, notYet } = chapter;
  const names = (ids: readonly ProductId[]) =>
    formatList(ids.map((id) => inSentence(productOf(id))));
  if (waiting.length > 0) {
    return waiting.length === 1
      ? `${names(waiting)} needs an answer first.`
      : `${names(waiting)} need an answer first.`;
  }
  if (notYet.length > 0 && waitsFor.length === 0) {
    return notYet.length === 1
      ? `Nocturne has no way for ${names(notYet)} yet. The other parts work without it.`
      : `Nocturne has no way for ${names(notYet)} yet. The other parts work without them.`;
  }
  return waitText(chapter, fromNightscout);
}

/** What is true after the preparation of one need. */
function preparedText({ need, product }: PlanStep): string {
  const name = product ? productOf(product).name : "";
  switch (need) {
    case "dexcom-share":
      return "Share is on, and you have the Dexcom sign-in ready.";
    case "librelinkup-follower":
      return "LibreLinkUp shows the glucose, and you have its sign-in ready.";
    case "eversense-follower":
      return "Eversense NOW shows the glucose, and you have its sign-in ready.";
    case "twiist-follower":
      return "You have the account that follows the pump ready.";
    case "app-shows-glucose":
      return `The phone with ${name} is ready.`;
    case "nightscout-secret":
      return "You have the address and the API secret of Nightscout.";
    default:
      return `You have the sign-in for ${name} ready.`;
  }
}

/** What is true when a chapter is finished. */
export function chapterResult(
  { id, steps, optional }: Pick<Chapter, "id" | "steps" | "optional">,
  reader: StepReader
): string {
  const has = (kind: StepKind) => steps.some((step) => step.kind === kind);
  switch (id) {
    case "get-ready":
      return [
        ...steps.filter(({ kind }) => kind === "prepare").map(preparedText),
        ...(has("install-server") ? ["Nocturne runs on your server."] : []),
      ].join(" ");
    case "site": {
      const source = steps.find((step) => step.product)?.product;
      return source
        ? `Your site is ready, and ${productOf(source).name} is set up in it.`
        : "Your site is ready.";
    }
    case "first-reading":
      if (reader.lacksReadings) return "You saw the first reading.";
      return has("enter-meter-value")
        ? "The first value shows in Nocturne."
        : "Glucose shows in Nocturne.";
    case "import":
      return "Nocturne has a copy of the history.";
    case "side-by-side":
      return "Nocturne reads from Nightscout, and Nightscout stays on.";
    case "glucose":
      // Before the first reading, it is only a connection.
      return optional
        ? "The glucose comes to Nocturne directly."
        : "The connection is active. The next part looks for the first reading.";
    case "insulin":
      return "The insulin and carbs come to Nocturne.";
    case "server":
      return "Your server is ready for the next part.";
    case "more-data":
      return "The other data comes to Nocturne.";
    case "followers":
      return "The other people and screens get glucose from Nocturne.";
    case "alerts":
      return has("make-alert-rule") ? "A test alert arrived." : alarmsOn(reader);
    case "more-alerts":
      return "A test alert arrived in each chat app.";
    case "turn-off-nightscout":
      return "You use only Nocturne.";
  }
}

/** Where a person does a step, in words. */
export function placeText(step: PlanStep, chapter: ChapterId, reader: StepReader): string {
  const { device } = stepText(step, chapter, reader);
  // A browser is not a thing that a phone has.
  const app = step.product === "phone-browser" ? undefined : stepProduct(step).name;
  return deviceText(device, reader, app);
}

export interface Community {
  readonly name: string;
  readonly href: string;
  /** People there answer questions about the app of the step, not about Nocturne. */
  readonly ofApp?: string;
}

/** Who can help with a step: the group of the app for a step in it, else Nocturne's own. */
export function communityOf(step: PlanStep, text: StepText): Community {
  const system = matrix.systems.find(({ id }) => SYSTEM_PRODUCTS[id] === step.product);
  const group = system && text.device === "wearer" ? matrix.groupOf(system.id) : undefined;
  if (system && group) return { name: group.name, href: group.link, ofApp: system.name };
  return { name: "Nocturne Discord", href: LINKS.discord };
}
