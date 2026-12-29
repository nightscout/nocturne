import type { ChapterId } from "./plan.js";
import type { LimitId, NeedId, OwnProductId, StepKind, Support } from "./products.js";

/*
 * Every label of the guide is in this file. No test depends on the wording.
 */

/** `product` is the name of the product or follower app of the step, for a step that has one. */
export function stepText(kind: StepKind, product = "Nocturne"): string {
  const texts: Record<StepKind, string> = {
    prepare: `Have this ready for ${product}.`,
    "choose-hosting": "Select a managed service, or use your own server.",
    "sign-up-provider":
      "Select a provider and sign up. The provider gives you the address of your site.",
    "get-domain": "Get a domain name and point it to your server.",
    "install-server": "Install Nocturne on your server.",
    "open-site": "Open your site and create your account.",
    "start-first-run": "Start the first-run setup of Nocturne and answer its questions.",
    "connect-in-setup": `In the first-run setup, select ${product} as the data source and follow the steps on the screen.`,
    "connect-nightscout-in-setup":
      "In the first-run setup, select to migrate your Nightscout data. Enter the address and the API secret. Nocturne then imports your history and continues to read from Nightscout.",
    "import-history":
      "Open Legacy > Move from Nightscout and import your history. The import only reads from Nightscout.",
    "compare-days": "Compare some days that you know in Nocturne and in Nightscout.",
    "connect-nightscout":
      "In Site settings > Connectors & apps, add the Nightscout connector and turn it on. Do not change your apps yet.",
    "add-connector": `In Site settings > Connectors & apps, add ${product}.`,
    "enter-account": `Enter the details of your ${product} account.`,
    "turn-on-connector": `Turn the ${product} connection on.`,
    "turn-on-cgm-backfill":
      "In the settings of the Glooko connector, open Advanced and turn on Include CGM backfill.",
    "copy-mylife-history":
      "While mylife Cloud answers, add the mylife connector and use Fill in missing history.",
    "import-file": `In Site settings > Connectors & apps, open ${product} and import the file of your export.`,
    "connect-google":
      "In Site settings > Connectors & apps, open Google Health, select Connect Google Health, and select the data to import.",
    "create-app-token": `In Site settings > Connectors & apps, create an API token for ${product}. Use one token for each app and phone.`,
    "enter-site-in-app": `In ${product}, open the Nightscout settings. Enter the address of your Nocturne site and the token.`,
    "scan-code": `In Site settings > Connectors & apps, add ${product} and scan the QR code with the app.`,
    "check-active": `Make sure that ${product} shows Active in Site settings > Connectors & apps.`,
    "skip-source-in-setup":
      "Continue the first-run setup without a data source. Nocturne cannot read a meter by itself.",
    "enter-meter-value": "In the Treatment log, add a BG check with the last value of your meter.",
    "check-glucose": "Make sure that your glucose shows in Nocturne.",
    "set-up-on-server": `Set up ${product} on your server. You do this one time for all the people on the server.`,
    "create-read-token": `Create an API token that can only read, for ${product}.`,
    "invite-member":
      "In Site settings > Sharing & privacy, create an invite and send the link to the person.",
    "create-guest-link": "In Site settings > Sharing & privacy, create a guest link.",
    "turn-on-public-link": "In Site settings > Sharing & privacy, turn on the public link.",
    "make-clock": "In the Clock section, make a clock and open its link on the screen.",
    "open-on-phone": "Open the address of your site on the phone, and sign in.",
    "open-guide": `Follow the guide for ${product}.`,
    "link-chat-account": `Link your ${product} account to your Nocturne account.`,
    "make-alert-rule": "In Alerts, make an alert rule for each alarm that you want from Nocturne.",
    "add-channel": `Add ${product} as a channel of the alert rule.`,
    "test-rule": "Test each alert rule.",
    "keep-device-alarms":
      "Keep the alarms of your CGM app, pump and loop app on. Nocturne does not replace them.",
    "check-nobody-uses-nightscout":
      "Nightscout gets no new data from an app that you move. Make sure that each person, app and screen that used Nightscout now uses Nocturne, and that your alert rules in Nocturne reach you.",
    "check-every-app":
      "Make sure that each app that sent data to Nightscout shows Active in Nocturne, and that each person who follows you can open Nocturne.",
    "check-alerts": "Make sure that your alert rules in Nocturne reach you.",
    "turn-off-nightscout-connector": "Turn the Nightscout connector off in Nocturne.",
    "export-nightscout": "Export the database of Nightscout and keep the file.",
    "stop-nightscout": "Stop the Nightscout site.",
  };
  return texts[kind];
}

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
