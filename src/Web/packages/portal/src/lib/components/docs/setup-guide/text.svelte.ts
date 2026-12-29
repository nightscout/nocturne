import type { ChapterId, Question } from "./plan.js";
import type { LimitId, NeedId, StepId, Support } from "./products.js";

/** `product` is the name of the product or follower app of the step, for a step that has one. */
export function stepText(step: StepId, product = "Nocturne"): string {
  const texts: Record<StepId, string> = {
    "choose-hosting": "Select a managed service, or use your own server.",
    "sign-up-provider":
      "Select a provider and sign up. The provider gives you the address of your site.",
    "install-server": "Install Nocturne on your server.",
    "open-site": "Open your site and create your account.",
    "import-history":
      "Open Legacy > Move from Nightscout and import your history. The import only reads from Nightscout.",
    "compare-days": "Compare some days that you know in Nocturne and in Nightscout.",
    "connect-nightscout":
      "In Site settings > Connectors & apps, add the Nightscout connector and turn it on. Do not change your apps yet.",
    "turn-on-write-back":
      "In the Nightscout connector, turn on Enable write-back. Then the people and apps that still read Nightscout also get the data of the apps that you move.",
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
    "check-glucose": "Make sure that your glucose shows in Nocturne.",
    "set-up-on-server": `Set up ${product} on your server. You do this one time for all the people on the server.`,
    "create-read-token": `Create an API token that can only read, for ${product}.`,
    "invite-member":
      "In Site settings > Sharing & privacy, create an invite and send the link to the person.",
    "create-guest-link": "In Site settings > Sharing & privacy, create a guest link.",
    "turn-on-public-link": "In Site settings > Sharing & privacy, turn on the public link.",
    "make-clock": "In the Clock section, make a clock and open its link on the screen.",
    "open-guide": `Follow the guide for ${product}.`,
    "link-chat-account": `Link your ${product} account to your Nocturne account.`,
    "make-alert-rule": "In Alerts, make an alert rule for each alarm that you want from Nocturne.",
    "add-channel": `Add ${product} as a channel of the alert rule.`,
    "test-rule": "Test each alert rule.",
    "keep-device-alarms":
      "Keep the alarms of your CGM app, pump and loop app on. Nocturne does not replace them.",
    "check-every-app":
      "Make sure that each app that sent data to Nightscout shows Active in Nocturne, and that each person who follows you can open Nocturne.",
    "check-alerts": "Make sure that your alert rules in Nocturne reach you.",
    "check-safe-to-disconnect":
      "Open Legacy > Move from Nightscout > Status and read the Safe to disconnect card.",
    "turn-off-nightscout-connector": "Turn the Nightscout connector off in Nocturne.",
    "export-nightscout": "Export the database of Nightscout and keep the file.",
    "stop-nightscout": "Stop the Nightscout site.",
  };
  return texts[step];
}

export function needText(need: NeedId): string {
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
    site: "Get your Nocturne site",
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

export function questionText(question: Question): string {
  const texts: Record<Question, string> = {
    hosting: "Where will your Nocturne site run?",
    sensor: "Which glucose sensor do you use?",
    system: "What runs your pump?",
    "sensor-app": "Which phone app shows your glucose?",
  };
  return texts[question];
}
