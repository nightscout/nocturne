import type { ChapterId } from "./plan.js";
import type { LimitId, NeedId, OwnProductId, Support } from "./products.js";

/*
 * The labels of the plan. What a step says is in steps.svelte.ts. No test depends on the wording.
 */

/** `product` is the name of the product that needs it. */
export function needText(need: NeedId, product: string): string {
  const texts: Record<NeedId, string> = {
    "dexcom-share": "The Dexcom account that you use with the Dexcom app, with Share turned on",
    "librelinkup-follower":
      "A LibreLinkUp account that follows the sensor and shows its glucose. If LibreLinkUp shows no glucose, Nocturne gets none from it",
    "eversense-follower": "An Eversense NOW account that follows the person who wears the sensor",
    "carelink-account": "The CareLink account and its country",
    "tandem-account": "The Tandem Source account and its region",
    "twiist-follower": "The account that follows the person who wears the pump",
    "glooko-account": "The Glooko account that gets the data of the pump",
    "tidepool-account": "The Tidepool account",
    "gluroo-secret": "The Gluroo Global Connect secret",
    "nightscout-secret": "The address and the API secret of the Nightscout site",
    "app-shows-glucose": `${product} on the phone, and it shows your glucose`,
    "other-nocturne-token": "The address of the other Nocturne site and an access token from it",
    "myfitnesspal-account": "The MyFitnessPal account",
    "google-account": "The Google account that has your Google Health data",
    "oura-export": "A data export from Oura",
    "home-assistant-hacs": "Home Assistant with HACS",
    "amazon-developer": "An Amazon developer account, which is free",
    "webhook-receiver": "A tool with a public address that accepts webhooks",
    "chat-account": "An account with the chat service",
    "server-turned-on":
      "The server must have this turned on. On your own server, you set it up first. With a managed service, ask your provider",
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
    "no-glucose-alerts":
      "Nocturne cannot alert you about a low or a high glucose, because its glucose alerts use only the readings of a sensor.",
    "not-checked": "Nobody checked yet that this works with Nocturne.",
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

export function chapterTitle(chapter: ChapterId): string {
  const texts: Record<ChapterId, string> = {
    "get-ready": "Get ready",
    site: "Create your Nocturne site",
    "first-reading": "See the first reading",
    import: "Copy your history",
    "side-by-side": "Run Nightscout and Nocturne side by side",
    glucose: "Get your glucose into Nocturne",
    insulin: "Add your insulin and carbs",
    server: "Prepare your server",
    "more-data": "Add more data",
    followers: "Share with other people and screens",
    alerts: "Set up alerts",
    "turn-off-nightscout": "Turn Nightscout off",
  };
  return texts[chapter];
}

/** The names of the products that have no brand. */
export function ownName(id: OwnProductId): string {
  const texts: Record<OwnProductId, string> = {
    "member-account": "Member account",
    "guest-link": "Guest link",
    "public-link": "Public link",
    clock: "Clock",
    "phone-browser": "Nocturne in the browser",
    "browser-extension": "Browser extension",
    "windows-widget": "Windows 11 widget",
    "windows-tray": "Windows tray app",
    pebble: "Pebble watchface",
    email: "Email",
    sms: "Twilio / SMS",
    webhook: "n8n or a webhook",
  };
  return texts[id];
}
