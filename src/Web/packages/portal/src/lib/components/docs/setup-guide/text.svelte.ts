import { HOME_ASSISTANT } from "@nocturne/app/constants/home-assistant";
import type { Chapter, ChapterId } from "./plan.js";
import type { LimitId, NeedId, OwnProductId, Phone, Support } from "./products.js";

/*
 * The labels of the plan. What a step says is in steps.svelte.ts. No test depends on the wording.
 */

/** `product` is the name of the product that needs it. */
export function needText(
  need: NeedId,
  product: string,
  hosting?: "hosted" | "self-hosted"
): string {
  const texts: Record<NeedId, string> = {
    "dexcom-share":
      "A phone with the Dexcom app, and the user name and password of its Dexcom account",
    "librelinkup-follower":
      "A LibreLinkUp account that follows the sensor and shows its glucose. If LibreLinkUp shows no glucose, Nocturne gets none from it",
    "eversense-follower": "An Eversense NOW account that follows the person who wears the sensor",
    "carelink-account": "The CareLink account and its country",
    "tandem-account": "The Tandem Source account and its region",
    "twiist-follower": "The account that follows the person who wears the pump",
    "glooko-account": "The Glooko account that gets the data of the pump",
    "tidepool-account": "The Tidepool account",
    "gluroo-secret": "The address and the secret of Gluroo Global Connect",
    "nightscout-secret": "The address and the API secret of the Nightscout site",
    "app-shows-glucose": `${product} on the phone, and it shows the glucose`,
    "other-nocturne-token":
      "The address of the other Nocturne site, and a person who can sign in there",
    "myfitnesspal-account": "The MyFitnessPal account",
    "google-account": "The Google account that has the Google Health data",
    "oura-export": "The sign-in for the Oura account",
    "home-assistant": `Home Assistant ${HOME_ASSISTANT.marketplaceFrom} or later, an administrator account in it, and a GitHub account. Or an older version with HACS`,
    "amazon-developer": "An Amazon developer account, which is free",
    "webhook-receiver": "A tool with a public address that accepts webhooks",
    "chat-account": `A ${product} account`,
    "server-turned-on": {
      hosted: `${product} on the server of your provider. Ask if they have it`,
      "self-hosted": `${product} on your server. You set it up first`,
      open: `${product} on the server. On your own server, you set it up first. With a provider, ask if they have it`,
    }[hosting ?? "open"],
    "provider-account":
      "The data for a new account with the provider, such as an email address. If the provider charges, also a way to pay",
    "own-device": "Your own phone or computer, for your own sign-in",
  };
  return texts[need];
}

export function limitText(limit: LimitId): string {
  const texts: Record<LimitId, string> = {
    "late-data": "This data arrives late, sometimes by hours. Alerts on it are late too.",
    "no-reservoir":
      "It does not show how much insulin is in the reservoir, or the level of the pump battery.",
    "file-import": "Nocturne does not get new data by itself. Import a new export each time.",
    "trio-old-records":
      "When you delete or change a record in Trio, the old record stays in Nocturne and still counts in the totals.",
    "store-listing-pending":
      "Until the widget is in the Microsoft Store, you must build it yourself.",
    "tv-store-pending":
      "Until the app is in Samsung's store, you must build it on a computer and install it from there. It needs a Samsung TV from 2022 or later.",
    "no-glucose-alerts":
      "This plan cannot make an alert for a low or a high glucose. The glucose alerts of Nocturne need the readings of a sensor.",
    "message-window":
      "An alert can fail when you sent the bot no message in the last 24 hours. The server can prevent this with an alert template.",
    "service-ends": "This service ends, and you cannot get its history after the end.",
  };
  return texts[limit];
}

export function supportText(support: Support): string {
  const texts: Record<Support, string> = {
    supported: "Works with Nocturne",
    limited: "Works with limits",
    ending: "Ends soon",
    "not-yet": "Not yet",
  };
  return texts[support];
}

/** `moves` is for a person whose data goes to Nightscout now. */
export function chapterTitle(chapter: ChapterId, moves = false): string {
  const texts: Record<ChapterId, string> = {
    "get-ready": "Get ready",
    site: "Create your Nocturne site",
    "first-reading": "See the first reading",
    import: "Copy the history",
    "side-by-side": "Run Nightscout and Nocturne side by side",
    glucose: moves ? "Move the glucose to Nocturne" : "Get the glucose into Nocturne",
    insulin: moves ? "Move the insulin and carbs to Nocturne" : "Add the insulin and carbs",
    server: "Prepare your server",
    "more-data": "Add more data",
    followers: "Share with other people and screens",
    alerts: "Set up alerts",
    "more-alerts": "Get alerts in more chat apps",
    "turn-off-nightscout": "Turn Nightscout off",
  };
  return texts[chapter];
}

/** Why a person does not connect something that they selected. */
export function coveredText(what: string, by: string): string {
  return `${by} sends this data. You do not need to connect ${what}.`;
}

/** Under a sensor or a pump of the picture that no known way connects, in the words of the plan. */
export const noWayDetail = (fromNightscout: boolean) =>
  fromNightscout ? "Only if Nightscout has it" : "Nocturne may not get its data";

/** For a search for a service that no question offers, because it ends. */
export const endingText = ({ name, instead }: { name: string; instead: string }) => [
  `The service of ${name} ends, so this guide does not connect it. The date can be different in each country. ${instead} takes its place.`,
  `If CamAPS FX runs the pump now, select CamAPS FX at “What runs the pump?”. The plan then connects ${instead}.`,
  `To keep the old data, copy it before the service ends. In Connectors & apps of Nocturne, add ${name} and use “Fill in missing history”.`,
];

/** What the lines and the words of the picture mean. */
export const legendText = () =>
  "A dashed line is planned. A solid line is connected. “Ready” is prepared, but no reading arrived yet.";

/**
 * Why a chapter has nothing to do now. During a move, Nightscout can have the data, and nobody
 * asked.
 */
export function waitText(
  { status, waitsFor }: Pick<Chapter, "status" | "waitsFor">,
  fromNightscout = false
): string {
  if (status === "needs-answer") return "It needs an answer first.";
  const texts: Record<Chapter["waitsFor"][number], string> = {
    glucose: "It waits for a way to get this glucose into Nocturne.",
    "late-glucose": "It waits, because the glucose would then arrive late.",
    insulin: "It waits, because Nocturne may not get this insulin.",
    followers: "It waits, because a person or a screen can use only Nightscout for now.",
    alerts: "It waits, because an alert can come only from Nightscout for now.",
    "new-owner": "It waits for the new owner, who sets up the alerts first.",
  };
  if (waitsFor[0]) return texts[waitsFor[0]];
  return fromNightscout
    ? "Nocturne can get this data only from Nightscout for now. If Nightscout does not have it, do not expect it in Nocturne. Keep Nightscout on."
    : "Nocturne may not get this data, so do not expect it in Nocturne.";
}

/**
 * For a person who sees the readings only on a receiver or a reader. `account` is the one that has
 * the readings of the sensor, and `onPhone` says that it gets them only from an app on a phone.
 */
export function noAppText(
  sensor: string,
  account: { readonly name: string; readonly onPhone: boolean } | null,
  { hasSite, fromNightscout }: { readonly hasSite: boolean; readonly fromNightscout: boolean }
): string {
  const why =
    account === null
      ? `Nocturne may not get glucose from the ${sensor}.`
      : account.onPhone
        ? `Nocturne gets the readings of the ${sensor} only from an app on a phone. A receiver or a reader is not sufficient.`
        : `${account.name} may not get the readings of the ${sensor} without an app on a phone.`;
  if (fromNightscout)
    return `${why} Until there is another way, Nocturne can get glucose only from Nightscout.`;
  return [
    why,
    ...(hasSite ? [] : ["You can set up a site now."]),
    "Do not expect glucose from this sensor. You can enter single values by hand in the Treatment log, as a BG check.",
  ].join(" ");
}

/** `about` is the question that has the phone, and `phone` is its answer. */
export interface PhoneReason {
  readonly about: "phone" | "viewer";
  readonly phone: Phone | "none";
  /** The person sets it up for somebody else, who looks at the glucose. */
  readonly helps?: boolean;
}

/** Which phone it is, as the person said it. */
export function phoneReason({ about, phone, helps }: PhoneReason): string {
  if (phone === "none") return "No phone shows the readings.";
  const isIphone = phone === "iphone";
  if (about === "phone") {
    return isIphone ? "An iPhone shows the readings." : "An Android phone shows the readings.";
  }
  if (helps) {
    return isIphone
      ? "That person will see the glucose on an iPhone."
      : "That person will see the glucose on an Android phone.";
  }
  return isIphone
    ? "You want to see the glucose on an iPhone."
    : "You want to see the glucose on an Android phone.";
}

/** The phone that these apps need, when it is not the one of the answer. `many` is for two or more. */
export function otherPhoneText(names: string, many: boolean, { phone }: PhoneReason): string {
  if (phone === "none") return many ? `${names} need a phone.` : `${names} needs a phone.`;
  if (phone === "iphone") {
    return many
      ? `${names} are only for an Android phone.`
      : `${names} is only for an Android phone.`;
  }
  return many ? `${names} are only for an iPhone.` : `${names} is only for an iPhone.`;
}

/** What a list leaves out because of the phone. */
export function shortListText({ phone }: PhoneReason): string {
  if (phone === "none") return "This list has no phone apps.";
  return phone === "iphone" ? "This list has no Android apps." : "This list has no iPhone apps.";
}

/**
 * For a plan where what runs the pump is an app for another phone. The guide never asks to change
 * it.
 */
export const keepRunnerText = () =>
  "Select what runs the pump now. Do not change what runs the pump because of this guide. Talk to the care team first.";

/** For a plan with an app that is for another phone than the one that the person selected. */
export const misfitTitle = (many: boolean) =>
  many ? "The apps and the phone do not match" : "The app and the phone do not match";

/** What to say about a plan that can need a phone, while the person has none. */
export const phoneText = () =>
  "No phone shows the readings now, and this plan can need the app of the sensor on a phone. Say first if an app reads the sensor.";

/** For a sensor that no connector is known to read, when no other app sends its glucose. */
export function noWayText(sensor: string, hasSite: boolean): string {
  return hasSite
    ? `Nocturne may not get glucose from the ${sensor} directly. If no other app or account sends its glucose to Nocturne, do not expect glucose from this sensor.`
    : `Nocturne may not get glucose from the ${sensor} directly. If no other app or account sends its glucose to Nocturne, do not expect glucose from this sensor. You can set up a site now.`;
}

/** The names of the products that have no brand. */
export function ownName(id: OwnProductId): string {
  const texts: Record<OwnProductId, string> = {
    "member-account": "Member account",
    "school-account": "Member account for a school",
    "guest-link": "Guest link",
    "public-link": "Public link",
    clock: "Clock",
    "phone-browser": "Nocturne in the browser",
    "browser-extension": "Browser extension",
    "windows-widget": "Windows 11 widget",
    "windows-tray": "Windows tray app",
    pebble: "Pebble watchface",
    "samsung-tv": "Samsung TV app",
    email: "Email",
    sms: "Twilio / SMS",
    webhook: "n8n or a webhook",
  };
  return texts[id];
}
