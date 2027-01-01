import Backpack from "@lucide/svelte/icons/backpack";
import BellOff from "@lucide/svelte/icons/bell-off";
import BedDouble from "@lucide/svelte/icons/bed-double";
import CircleSlash from "@lucide/svelte/icons/circle-slash";
import Cloud from "@lucide/svelte/icons/cloud";
import Droplet from "@lucide/svelte/icons/droplet";
import HandHelping from "@lucide/svelte/icons/hand-helping";
import HeartHandshake from "@lucide/svelte/icons/heart-handshake";
import House from "@lucide/svelte/icons/house";
import Laptop from "@lucide/svelte/icons/laptop";
import Pen from "@lucide/svelte/icons/pen";
import RadioReceiver from "@lucide/svelte/icons/radio-receiver";
import Server from "@lucide/svelte/icons/server";
import Smartphone from "@lucide/svelte/icons/smartphone";
import Sprout from "@lucide/svelte/icons/sprout";
import Stethoscope from "@lucide/svelte/icons/stethoscope";
import Syringe from "@lucide/svelte/icons/syringe";
import User from "@lucide/svelte/icons/user";
import Users from "@lucide/svelte/icons/users";
import { installPlaces } from "../install/install-places.svelte.js";
import { deviceLook, lookOf } from "./looks.js";
import { matrix, type PumpId, type SensorApp, type SensorId } from "./matrix.js";
import {
  productOfSystem,
  systemOptions,
  type Question as Asked,
  type SystemOption,
} from "./plan.js";
import {
  CHAT_APPS,
  MORE_SOURCES,
  PRODUCTS,
  PUMP_ACCOUNT,
  SENSOR_ACCOUNT,
  SENSOR_APPS,
  product,
  type ProductId,
  onlyPhone,
  type Phone,
} from "./products.js";
import { QUESTION_IDS, type Option, type Question, type QuestionId } from "./types.js";

/** An app that can read the sensor and send to Nocturne, beside the app of its maker. */
export interface AppChoice extends Omit<SensorApp, "id"> {
  readonly id: ProductId;
  /** The person selected it, and the matrix does not say that it reads this sensor. */
  readonly unlisted?: boolean;
}

/** What the wording and the options of a question depend on. */
export interface Asker {
  /** The person who reads the guide has the diabetes. */
  readonly self: boolean;
  /** The person sets it up for somebody else, who then looks at the glucose. */
  readonly helps?: boolean;
  /** The name to print, or empty. */
  readonly name: string;
  readonly sensor: SensorId | undefined;
  readonly sensorMaker: string | undefined;
  /** The name of the app that the maker of the sensor has for it, when the matrix has it. */
  readonly makerApp: string | undefined;
  readonly pump: PumpId | undefined;
  /** The answer about what runs the pump, as it is saved. */
  readonly runner?: readonly string[];
  readonly places: readonly PlaceId[];
  /** Which phone shows the readings. Missing without an answer. */
  readonly phone?: PhoneAnswer;
  /** The phone of the person who looks at the glucose. Missing when nobody knows it. */
  readonly viewerPhone?: Phone;
  /** For each phone. `question` takes out the ones that do not fit. */
  readonly sensorApps: readonly AppChoice[];
  /** The matrix says which apps read the sensor. Else the list has each app, whatever it reads. */
  readonly knowsApps: boolean;
  /** The chat apps for alerts, the first one first. */
  readonly chats: readonly ProductId[];
  /** Something else that only the owner of a server can turn on. */
  readonly onServer?: ProductId;
  /** The site is there already. */
  readonly hasSite: boolean;
}

/** One sentence for each reader, so a translator gets whole sentences. */
export function voice(
  { self, name }: Pick<Asker, "self" | "name">,
  mine: string,
  named: string,
  other: string
): string {
  if (self) return mine;
  return name ? named : other;
}

/** The question of the guide that answers what the plan asks. */
export const QUESTION_OF: Readonly<Record<Asked, QuestionId>> = {
  hosting: "hosting",
  sensor: "glucose",
  app: "app",
  pump: "pump",
  system: "runner",
};

export const PLACE_IDS = ["phone", "bed", "computer", "home"] as const;
export type PlaceId = (typeof PLACE_IDS)[number];

/** What a person can use in each place. The place comes first, and the names of products after it. */
export const DISPLAYS: Readonly<Record<PlaceId, readonly ProductId[]>> = {
  phone: ["phone-browser", "loopfollow", "prelude", "sugarmate", "nightwatch"],
  bed: ["clock", "sugarpixel"],
  computer: ["browser-extension", "windows-widget", "windows-tray"],
  home: ["samsung-tv", "alexa", "homeassistant"],
};

/** The way in that fits each kind of person, as the docs about sharing pair them. */
export const PEOPLE = {
  family: "member-account",
  school: "school-account",
  clinic: "guest-link",
} as const satisfies Record<string, ProductId>;

export const wayInOf = (person: string): ProductId | undefined =>
  Object.entries(PEOPLE).find(([id]) => id === person)?.[1];

const words = (...parts: (string | readonly string[] | undefined)[]) =>
  parts.flatMap((part) => part ?? []).join(" ");

const wordsOf = (id: ProductId | null) =>
  id ? words(product(id).name, product(id).searchTerms) : undefined;

function sensors(): Option[] {
  return [
    ...matrix.sensors.map(({ id, name, maker }) => ({
      id,
      title: name,
      description: SENSOR_ACCOUNT[id] === null ? notDirectly() : undefined,
      search: words("cgm", maker, wordsOf(SENSOR_ACCOUNT[id])),
      ...deviceLook("sensor", id),
    })),
    {
      id: "meter",
      title: "A meter with test strips",
      description: "You enter each value. Nocturne cannot alert you about them.",
      icon: Droplet,
      search: "finger prick bg",
    },
  ];
}

function pumps(): Option[] {
  return matrix.pumps.map(({ id, name, maker }) => ({
    id,
    title: name,
    search: words(maker, wordsOf(PUMP_ACCOUNT[id])),
    ...deviceLook("pump", id),
  }));
}

function platformText(id: ProductId): string | undefined {
  const phone = onlyPhone(id);
  if (phone === undefined) return undefined;
  return phone === "iphone" ? "An iPhone app" : "An Android app";
}

function runner(pump: PumpId, option: SystemOption): Option {
  switch (option.kind) {
    case "by-hand":
      return {
        id: option.id,
        title: "No automation",
        description: "The pump does what a person sets on it.",
        icon: Syringe,
        search: "manual by hand",
      };
    case "own-automation":
      return {
        id: option.id,
        title: option.name ?? option.id,
        description: "The automation of the pump or its app",
        icon: RadioReceiver,
        search: "automatic itself",
      };
    default: {
      const app = productOfSystem(pump, option.id);
      const facts = option.withoutSource
        ? [
            "It is possible that this app cannot run this pump. Select it only if it runs the pump now.",
          ]
        : undefined;
      return {
        id: option.id,
        title: option.name ?? option.id,
        description: app ? platformText(app) : undefined,
        facts,
        search: words("diy open source", wordsOf(app)),
        ...(app ? lookOf(app, "app") : { icon: Smartphone }),
      };
    }
  }
}

/** The answer for the app that comes with the sensor. The plan of a person without an answer has it. */
export const MAKER_APP = "maker-app";
/** The answer of a person who sees the readings only on a receiver or a reader. */
export const NO_APP = "no-app";
/**
 * Kept for a person without a phone who did not answer. The plan is the one of "No app", and the
 * guide does not say that the person said so.
 */
export const APP_NOT_SURE = "not-sure";
/** The answer about the phone of a person who has none. */
export const NO_PHONE = "none";
export type PhoneAnswer = Phone | typeof NO_PHONE;

/**
 * An app for both kinds of phone fits each of them, and no app fits a person without a phone. An
 * account needs none.
 */
export const fitsPhone = (id: ProductId, phone: PhoneAnswer | undefined) =>
  phone === undefined ||
  product(id).role === "account" ||
  product(id).role === "extra" ||
  (phone !== NO_PHONE && [undefined, phone].includes(onlyPhone(id)));

/** The question whose answer decides which apps `id` has. */
export const phoneQuestion = (id: QuestionId, { self }: Pick<Asker, "self">) =>
  id === "displays" && !self ? "viewer" : "phone";

/** The answer that decides which apps the question has. */
export const phoneFor = (id: QuestionId, asker: Asker): PhoneAnswer | undefined =>
  id === "displays" ? asker.viewerPhone : asker.phone;

/** The options of a question about apps, and the ones for another phone. */
function byPhone<T>(
  items: readonly T[],
  app: (item: T) => ProductId | null,
  phone: PhoneAnswer | undefined,
  option: (item: T) => Option
): { options: Option[]; otherPhone: Option[] } {
  const fits = (item: T) => {
    const id = app(item);
    return id === null || fitsPhone(id, phone);
  };
  return {
    options: items.filter(fits).map(option),
    otherPhone: items.filter((item) => !fits(item)).map(option),
  };
}

const noApp = (): Option => ({
  id: NO_APP,
  title: "No app",
  description: "Only a receiver or a reader shows the readings.",
  icon: RadioReceiver,
  search: "receiver reader",
});

/** Without a phone, "No app" is the usual answer. With one, the app on it shows the readings. */
function sensorAppOptions(asker: Asker): { options: Option[]; otherPhone: Option[] } {
  const { options, otherPhone } = byPhone(asker.sensorApps, ({ id }) => id, asker.phone, sensorApp);
  const apps = [makerApp(asker), ...options];
  if (asker.phone === NO_PHONE) return { options: [noApp(), ...apps], otherPhone };
  return { options: asker.phone ? apps : [...apps, noApp()], otherPhone };
}

/** The phone app that an answer is. Missing for the pump itself. */
export const systemApp = (pump: PumpId, { kind, id }: SystemOption) =>
  kind === "open-source" || kind === "unlisted" ? productOfSystem(pump, id) : null;

const notDirectly = () => "Nocturne may not get glucose from it directly.";

function makerApp({ sensor, sensorMaker, makerApp: name }: Asker): Option {
  const known = name ? `The ${name} app` : sensorMaker && `The app from ${sensorMaker}`;
  return {
    id: MAKER_APP,
    title: known ?? "The app that came with the sensor",
    description:
      sensor && SENSOR_ACCOUNT[sensor] === null
        ? notDirectly()
        : known && "The app that comes with the sensor",
    search: "official original",
    ...(sensor ? deviceLook("sensor", sensor) : { icon: Droplet }),
  };
}

const sensorApp = ({ id, note, only, unlisted }: AppChoice): Option => ({
  id,
  title: product(id).name,
  description: platformText(id),
  facts: [
    ...(only ?? []).map((version) => `Only for this version of the sensor: ${version}`),
    ...(note ? [note] : []),
    ...(unlisted
      ? [
          "It is possible that this app cannot read this sensor. Select it only if it shows the readings now.",
        ]
      : []),
  ],
  search: wordsOf(id),
  ...lookOf(id, "app"),
});

function displayText(id: ProductId): string | undefined {
  switch (id) {
    case "phone-browser":
      return "There is no app to install.";
    case "clock":
      return "Nocturne on a spare phone or tablet";
    case "sugarpixel":
      return "A glucose display that you buy";
    case "samsung-tv":
      return "Alerts over what is playing";
    default:
      return product(id).support === "not-yet" ? "Not yet in Nocturne" : platformText(id);
  }
}

function displays({ places, viewerPhone }: Asker) {
  const headings: Record<PlaceId, string> = {
    phone: "On a phone",
    bed: "Beside the bed",
    computer: "On a computer",
    home: "At home",
  };
  const things = PLACE_IDS.filter((place) => places.includes(place)).flatMap((place) =>
    DISPLAYS[place].map((id) => ({ id, place }))
  );
  return byPhone(
    things,
    ({ id }) => id,
    viewerPhone,
    ({ id, place }) => ({
      id,
      group: headings[place],
      title: product(id).name,
      description: displayText(id),
      search: wordsOf(id),
      ...lookOf(id, "view"),
    })
  );
}

/** What each one adds, from what its connector reads and what Nocturne takes from its uploads. */
function addsText(id: (typeof MORE_SOURCES)[number]): string {
  const texts: Record<typeof id, string> = {
    "nightscout-uploader": "An Android app that sends the glucose of a sensor",
    tidepool: "Glucose, meter values, bolus insulin and carbs. The data can be hours late.",
    gluroo: "Glucose, meter values, bolus insulin, carbs and notes",
    nocturneremote:
      "A different Nocturne site of the same person, with its data, such as sleep and heart rate",
    myfitnesspal: "The food that you log. You can add it to carbs that Nocturne has.",
    googlehealth: "Steps, heart rate, weight, sleep, meals and drinks",
    oura: "Sleep, heart rate and steps, from a file that you get from Oura",
  };
  return texts[id];
}

function moreSources({ phone }: Asker): { options: Option[]; otherPhone: Option[] } {
  const { options, otherPhone } = byPhone(
    MORE_SOURCES,
    (id) => id,
    phone,
    (id) => ({
      id,
      title: product(id).name,
      description: addsText(id),
      search: wordsOf(id),
      ...lookOf(id, product(id).role),
    })
  );
  const nothing: Option = { id: "nothing", title: "Nothing else", icon: CircleSlash, alone: true };
  return { options: [nothing, ...options], otherPhone };
}

const matches = (option: Option, term: string) =>
  words(option.title, option.description, option.search).toLowerCase().includes(term);

/** The options that have the words of a search in them. An empty search has all of them. */
export function searched(options: readonly Option[], query: string): Option[] {
  const term = query.trim().toLowerCase();
  return options.filter((option) => matches(option, term));
}

/**
 * An answer of another question, also of one that is not asked before an earlier answer.
 * `otherPhone` is for an app that this question does not have for the phone of the person.
 */
export function answerElsewhere(
  id: QuestionId,
  query: string,
  asker: Asker
): { title: string; id: QuestionId; question: string; otherPhone: boolean } | undefined {
  const sensorApps = SENSOR_APPS.map((app) => ({ id: app }));
  const every = { ...asker, sensorApps, places: PLACE_IDS, runner: [] };
  const askers = matrix.pumps.map((pump) => ({ ...every, pump: pump.id }));
  const others = QUESTION_IDS.filter(
    (other) => other !== id && (other !== "viewer" || !asker.self)
  );
  const questions = others.flatMap((other) =>
    (other === "runner" ? askers : askers.slice(0, 1)).map((each) => question(other, each))
  );
  const term = query.trim().toLowerCase();
  const all = questions.flatMap(({ id, title: question, options, otherPhone = [] }) => [
    ...searched(options, term).map(({ title }) => ({ title, id, question, otherPhone: false })),
    ...searched(otherPhone, term).map(({ title }) => ({ title, id, question, otherPhone: true })),
  ]);
  // The words of an account also find the devices behind it, so a name that fits comes first.
  return (
    all.find(({ title }) => title.toLowerCase() === term) ??
    all.find(({ title }) => title.toLowerCase().includes(term)) ??
    all[0]
  );
}

/** A service that ends, which no question offers, and the one to use in its place. */
export function endingService(query: string): { name: string; instead: string } | undefined {
  const term = query.trim().toLowerCase();
  const found = PRODUCTS.find(
    ({ leadsTo, name, searchTerms }) =>
      leadsTo &&
      // "mylife app" has the name in it.
      (term.includes(name.toLowerCase()) || words(name, searchTerms).toLowerCase().includes(term))
  );
  return found?.leadsTo && { name: found.name, instead: product(found.leadsTo).name };
}

/** What a person can still do when a search finds no answer in any question. */
export function noAnswerText(id: QuestionId): string {
  return id === "glucose"
    ? "The guide has no sensor with that name. You can prepare your site, but the guide cannot connect the sensor."
    : "There is no answer with that name. You can continue without it, and the rest of the guide works.";
}

const phones = (): Option[] => [
  { id: "iphone", title: "An iPhone", icon: Smartphone, search: "apple ios" },
  { id: "android", title: "An Android phone", icon: Smartphone, search: "samsung pixel google" },
];

const appleText = () =>
  "If the back of the phone has an apple on it, it is an iPhone. Other phones are usually Android.";

export function question(id: QuestionId, asker: Asker): Question {
  const { pump } = asker;
  switch (id) {
    case "who":
      // The three answers of Nocturne's own setup (`WhoFor.svelte`), which asks this again.
      return {
        id,
        topic: "who",
        title: "Who is this setup for?",
        options: [
          { id: "self", title: "Me", description: "I have diabetes.", icon: User },
          {
            id: "caregiver",
            title: "Someone I care for",
            description: "A child, partner, or parent.",
            icon: HeartHandshake,
            search: "son daughter",
          },
          {
            id: "helper",
            title: "I'm setting it up for someone else",
            description: "I will hand it over to them when it is ready.",
            icon: HandHelping,
            search: "friend patient",
          },
        ],
        help: [
          "Think of the person whose glucose you want to see.",
          "If that is you, select Me. Without an answer, the guide speaks to you as that person.",
        ],
      };
    case "start":
      return {
        id,
        topic: "start",
        title: "Do you use Nocturne or Nightscout now?",
        options: [
          { id: "new", title: "No, I am new to both", icon: Sprout },
          {
            id: "nightscout",
            title: "I use Nightscout",
            description: "It stays on while you try Nocturne.",
            logo: "nightscout",
            search: "ns cgm in the cloud",
          },
          {
            id: "nocturne",
            title: "I have a Nocturne site",
            description: "You want to connect more to it.",
            logo: "nocturne",
          },
          {
            id: "both",
            title: "I have both",
            description: "Your Nocturne site does not replace Nightscout yet.",
            logo: "nocturne",
            search: "nightscout ns",
          },
        ],
        help: [
          "Both are websites that show glucose. If you do not know the names, you are new to both.",
          "Without an answer, the plan starts from the beginning.",
        ],
      };
    case "glucose":
      return {
        id,
        topic: "glucose",
        title: voice(
          asker,
          "What measures your glucose?",
          `What measures ${asker.name}'s glucose?`,
          "What measures their glucose?"
        ),
        options: sensors(),
        help: [
          "Look at the box of the sensor, or at the app that shows the glucose.",
          "Without an answer, the plan can prepare your site, but it cannot connect the sensor. You can answer later.",
        ],
      };
    case "phone":
      return {
        id,
        topic: "glucose",
        title: "Which phone shows the readings?",
        options: [
          ...phones(),
          {
            id: NO_PHONE,
            title: "No phone",
            description: "A receiver or a reader shows them.",
            icon: RadioReceiver,
          },
        ],
        help: [
          "Nocturne gets the readings of most sensors from the app on a phone, and not from a receiver or a reader.",
          appleText(),
          "Without an answer, the steps say only “the phone”.",
        ],
      };
    case "app": {
      const apps = sensorAppOptions(asker);
      return {
        id,
        topic: "glucose",
        title: voice(
          asker,
          "Which app reads your sensor?",
          `Which app reads ${asker.name}'s sensor?`,
          "Which app reads their sensor?"
        ),
        lead:
          asker.knowsApps || asker.phone === NO_PHONE || asker.sensorApps.length === 0
            ? undefined
            : "Not every app in this list can read every sensor. Select the one that shows the readings now.",
        ...apps,
        help: [
          ...(asker.phone === NO_PHONE
            ? [
                "If you see the glucose only on a receiver or a reader, select “No app”. Without an answer, the plan uses that.",
                "If a phone does show the glucose, go back and select that phone.",
                "Loop, Trio and AAPS run on a phone. If you use one of them, go back and select its phone. Then you can select the app in a later question.",
              ]
            : [
                "Look at the phone that shows the glucose. The name of the app is below its icon.",
                "Most people use the app that comes with the sensor. Without an answer, the plan uses that app.",
                "If you use Loop, Trio or AAPS, select the app of the sensor here. You select Loop, Trio or AAPS in a later question.",
              ]),
        ],
      };
    }
    case "insulin":
      return {
        id,
        topic: "insulin",
        title: voice(
          asker,
          "How do you take insulin?",
          `How does ${asker.name} take insulin?`,
          "How do they take insulin?"
        ),
        options: [
          { id: "pump", title: "With a pump", icon: RadioReceiver, search: "pod tube" },
          { id: "pen", title: "With a pen or a syringe", icon: Pen, search: "mdi injection" },
          { id: "none", title: "No insulin", icon: CircleSlash },
        ],
        help: [
          "A pump stays on the body and gives insulin by itself. A pen or a syringe is used for each dose.",
          "Without an answer, the plan sets up glucose only. You can add insulin later.",
        ],
      };
    case "pump":
      return {
        id,
        topic: "insulin",
        title: "Which pump is it?",
        options: pumps(),
        help: [
          "The name is on the pump, or on the first screen of its app.",
          "Without an answer, the plan sets up glucose only. You can add the pump later.",
        ],
      };
    case "runner":
      return {
        id,
        topic: "insulin",
        title: "What runs the pump?",
        lead: "This tells the guide which app or account has the data of the pump.",
        ...(pump
          ? byPhone(
              systemOptions(pump, matrix, asker.runner),
              (option) => systemApp(pump, option),
              asker.phone,
              (option) => runner(pump, option)
            )
          : { options: [] }),
        help: [
          "If a person built a special app for the pump, select the name of that app.",
          "Without an answer, the plan sets up glucose only. You can answer later.",
        ],
      };
    case "places":
      return {
        id,
        topic: "places",
        title: "Where do you want to see the glucose?",
        lead: "Select all the places that you want.",
        several: true,
        options: [
          { id: "phone", title: "On a phone", icon: Smartphone, search: "mobile" },
          { id: "bed", title: "Beside the bed", icon: BedDouble, search: "night bedroom clock" },
          { id: "computer", title: "On a computer", icon: Laptop, search: "desktop work" },
          {
            id: "home",
            title: "At home",
            description: "With a speaker, or in a smart home",
            icon: House,
            search: "voice",
          },
        ],
        help: [
          "Start with one place. A phone is a good first one.",
          "Without an answer, you see glucose on your Nocturne site. You can add places later.",
        ],
      };
    case "viewer":
      return {
        id,
        topic: "places",
        title: asker.helps
          ? "On which phone will that person see the glucose?"
          : "On which phone do you want to see the glucose?",
        lead: asker.helps
          ? "Select the phone of the person who looks at the glucose."
          : "Select your own phone. It can be different from the phone that shows the readings now.",
        options: phones(),
        help: [
          appleText(),
          "The next question then has only the apps for that phone.",
          "For both kinds of phone, continue without an answer. The guide then shows the apps for both.",
        ],
      };
    case "displays":
      return {
        id,
        topic: "places",
        title: "What do you want to use there?",
        lead: "Select the things that you have, or that you want to try.",
        several: true,
        ...displays(asker),
        help: [
          "You do not need to buy anything. A browser shows your Nocturne site on each device.",
          "Without an answer, you see glucose on your Nocturne site. You can add things later.",
        ],
      };
    case "people":
      return {
        id,
        topic: "people",
        title: "Who else wants to see it?",
        lead: "Each person gets their own access. You can remove it at any time.",
        several: true,
        options: [
          {
            id: "family",
            title: "Family or friends",
            icon: Users,
            search: "partner parent grandparent",
          },
          { id: "school", title: "School or childcare", icon: Backpack, search: "nurse teacher" },
          {
            id: "clinic",
            title: "A care team",
            description: "A link for one visit. It works one time and stops after 48 hours.",
            icon: Stethoscope,
            search: "doctor clinic nurse",
          },
          { id: "nobody", title: "Nobody else", icon: User, alone: true },
        ],
        help: [
          "You can invite people on any day after the setup. A care team that needs access for a longer time can get an account too.",
          "Without an answer, the plan invites nobody.",
        ],
      };
    case "more":
      return {
        id,
        topic: "more",
        title: "Do you use any of these too?",
        lead: "Each one can add data to Nocturne. You do not need any of them.",
        several: true,
        ...moreSources(asker),
        help: [
          "If you do not know these names, select “Nothing else”. The plan is complete without them.",
          "You can add one on any day after the setup.",
          "Bolus insulin is a dose for a meal or a correction.",
        ],
      };
    case "chat":
      return {
        id,
        title:
          asker.chats.length > 0
            ? "Which chat apps do you want for alerts?"
            : "Do you also want alerts in a chat app?",
        lead:
          asker.chats.length > 0
            ? "You can add another app, or clear one that you do not want."
            : "Select one app. You can add another one later.",
        // The first time, one app is sufficient to start.
        several: asker.chats.length > 0,
        options: [
          ...CHAT_APPS.map((id) => ({
            id,
            title: product(id).name,
            description: product(id).limits.includes("message-window")
              ? "An alert can fail 24 hours after your last message."
              : undefined,
            search: wordsOf(id),
            ...lookOf(id, "alert"),
          })),
          {
            id: "not-now",
            title: "Not now",
            icon: BellOff,
            alone: true,
          },
        ],
        help: [
          "Select an app that you use each day and that can make a sound at night. If you use none of them, select “Not now”.",
          "A chat app needs a bot. A provider runs it for you. On your own server, you set it up first.",
          "To change the answer later, open your plan and select “Change an answer”.",
        ],
      };
    case "hosting":
      if (asker.hasSite) {
        return {
          id,
          topic: "hosting",
          title: "Where does your Nocturne run?",
          lead: [
            ...(asker.chats.length > 0 || !asker.onServer
              ? ["The alerts in a chat app need a bot, and the answer says who sets it up."]
              : []),
            ...(asker.onServer
              ? [
                  `${product(asker.onServer).name} works only if the server has it turned on. Your answer tells the guide who does that.`,
                ]
              : []),
          ].join(" "),
          options: [
            { id: "hosted", title: "A provider runs it", icon: Cloud, search: "managed cloud" },
            {
              id: "self-hosted",
              title: "It runs on my own server",
              icon: Server,
              search: "self-host docker raspberry pi vps linux",
            },
          ],
          help: [
            "If you signed up on a website and installed nothing, a provider runs it.",
            ...(asker.chats.length > 0 || !asker.onServer
              ? ["Without an answer, the plan cannot say how the bot gets on the server."]
              : []),
            ...(asker.onServer
              ? [
                  `Without an answer, the plan cannot say who turns on ${product(asker.onServer).name}.`,
                ]
              : []),
          ],
        };
      }
      return {
        id,
        topic: "hosting",
        title: "Where will your Nocturne run?",
        lead: "Nocturne is a website of your own. It needs a computer that is always on.",
        options: [
          {
            id: "hosted",
            title: "A provider runs it",
            description: "You sign up, and the provider stores the data.",
            facts: [
              "Cost: the provider sets the price.",
              "Time: you install nothing.",
              "Later: the provider nocturne.run does the updates and the backups. For another one, read its page.",
            ],
            icon: Cloud,
            search: "managed hosted cloud",
          },
          {
            id: "self-hosted",
            title: "I run it on my own server",
            description: "You install it, and the data stays on your server.",
            facts: [
              "Cost: from nothing to a monthly price for a rented server.",
              "Time: longer than with a provider, because you install it.",
              "Later: on most servers, Nocturne updates itself. In Home Assistant, you install each update. The backups and the rest of the server are your job.",
            ],
            icon: Server,
            search: "self-host docker raspberry pi vps linux",
          },
        ],
        help: [
          "If you do not know what a server is, a provider is the shorter way.",
          "Without an answer, the plan stops before the site. You can answer later.",
        ],
      };
    case "server":
      return {
        id,
        topic: "hosting",
        title: "Which server do you have?",
        lead: "The guide selects an installation guide from your answer.",
        options: installPlaces(),
        help: [
          "If you do not know, you probably have no server. A provider can run Nocturne for you, or you can make a free server at Oracle Cloud.",
          "If you rented a server or use a Raspberry Pi, select A Linux server.",
          "If you skip this question, the plan makes a free server at Oracle Cloud.",
        ],
      };
  }
}
