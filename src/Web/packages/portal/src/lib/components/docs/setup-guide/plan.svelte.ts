import Droplet from "@lucide/svelte/icons/droplet";
import Laptop from "@lucide/svelte/icons/laptop";
import MonitorSmartphone from "@lucide/svelte/icons/monitor-smartphone";
import Pen from "@lucide/svelte/icons/pen";
import RadioReceiver from "@lucide/svelte/icons/radio-receiver";
import Smartphone from "@lucide/svelte/icons/smartphone";
import TabletSmartphone from "@lucide/svelte/icons/tablet-smartphone";
import Users from "@lucide/svelte/icons/users";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { question, voice, type Asker } from "./questions.svelte.js";
import type {
  Chapter,
  CommunityId,
  Device,
  Option,
  PictureNode,
  Plan,
  QuestionId,
  SetupPictureModel,
  Step,
} from "./types.js";

export interface PlanInput extends Asker {
  answers: Partial<Record<QuestionId, string[]>>;
  answered(question: QuestionId): boolean;
}

type AidId = Exclude<CommunityId, "nocturne">;
const AID_IDS: AidId[] = ["loop", "trio", "aaps"];

function selected(input: PlanInput, id: QuestionId): Option[] {
  return question(id, input).options.filter((option) => input.has(id, option.id));
}

/** The app that runs the pump and sends its own copy of glucose and insulin. */
function aidOf(input: PlanInput): AidId | undefined {
  return AID_IDS.find((id) => input.has("runner", id));
}

export function deviceLabel(device: Device, input: Asker): string {
  switch (device) {
    case "here":
      return "On this phone or computer";
    case "server":
      return "On your server";
    case "bedside":
      return "On the screen beside the bed";
    case "viewer":
      return input.self ? deviceLabel("wearer", input) : "On your own phone";
    case "follower":
      return "On the phone that has LoopFollow";
    case "wearer":
      if (input.has("phone", "iphone")) {
        return voice(input, "On your iPhone", `On ${input.name}'s iPhone`, "On their iPhone");
      }
      if (input.has("phone", "android")) {
        return voice(
          input,
          "On your Android phone",
          `On ${input.name}'s Android phone`,
          "On their Android phone"
        );
      }
      return voice(input, "On your phone", `On ${input.name}'s phone`, "On their phone");
  }
}

const NO_CONNECTION = {
  problem: "The page does not open",
  fix: "Make sure that this device is online. Then open the page again.",
};
const WRONG_PASSWORD = {
  problem: "The name or the password is not accepted",
  fix: "Sign in to the app of that company with the same name and password. If that works, type them again here.",
};
const NO_READING_YET = {
  problem: "There is no number yet",
  fix: "Wait 10 minutes and look again. A new reading usually comes each 5 minutes.",
};

function siteChapter(input: PlanInput): Chapter {
  if (input.has("start", "nocturne")) {
    return {
      id: "site",
      title: "Tell the guide where your site is",
      result: "The buttons in this guide open your own Nocturne.",
      needs: ["The address of your Nocturne site"],
      minutes: [1, 2],
      connects: ["nocturne"],
      steps: [addressStep()],
    };
  }
  if (input.has("hosting", "self-host")) return serverChapter(input);
  return {
    id: "site",
    title: "Get your Nocturne site",
    result: "You have a site of your own. It is empty for now.",
    needs: ["An email address", "Possibly a payment method"],
    minutes: [5, 10],
    connects: ["nocturne"],
    steps: [
      {
        id: "site-provider",
        title: "Choose a provider",
        body: [
          "A provider runs Nocturne for you and stores the glucose data. The page lists them, with a link to each one.",
          "A provider can require payment. Look at the price before you sign up.",
        ],
        device: "here",
        action: { label: "See the providers", href: "/docs/managed-service" },
        sees: "The website of the provider, with a button to sign up.",
        fixes: [NO_CONNECTION],
        community: "nocturne",
      },
      {
        id: "site-account",
        title: "Sign up and name your site",
        body: [
          "The name becomes a part of the address. You can use any name.",
          "Other people can see the address, so you can leave out a full name.",
        ],
        device: "here",
        picture: { kind: "screenshot", id: "first-run", result: true },
        sees: "Your new Nocturne. It is empty, and that is correct.",
        fixes: [
          {
            problem: "The name is already used",
            fix: "Add a word or a number to it, then try again.",
          },
          {
            problem: "The page wants a passkey",
            fix: "A passkey is the usual unlock of this device, for example your face or a PIN. Follow the message on the screen.",
          },
        ],
        community: "nocturne",
      },
      addressStep(),
    ],
  };
}

function addressStep(): Step {
  return {
    id: "site-address",
    title: "Enter the address of your site",
    body: ["The buttons in this guide can then open the correct page for you."],
    device: "here",
    address: true,
    sees: "Your address in the field, with no error below it.",
    fixes: [
      {
        problem: "I do not know the address",
        fix: "Open your Nocturne. The address is at the top of the browser. Copy it into the field.",
      },
    ],
    community: "nocturne",
  };
}

/** SAMPLE: the install script guide, cut into single steps. #7967 shares them with the guide. */
function serverChapter(input: PlanInput): Chapter {
  const host = docsSite.shown;
  const other = selected(input, "server").find((option) => option.id !== "linux");
  // @wc-ignore
  const records = `${host}      A   <the IP address of your server>\n*.${host}    A   <the IP address of your server>`;
  // @wc-ignore
  const download =
    "curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/install.sh -o install.sh";
  // @wc-ignore
  const run = `sudo BASE_DOMAIN=${host} bash install.sh`;
  const again = {
    problem: "The installer stops with an error",
    fix: "Run the same command again. It continues where it stopped, and it keeps your keys.",
  };
  const start: Step[] = other
    ? [
        {
          id: "server-prepare",
          title: `Prepare ${other.title}`,
          body: [
            "The installation guide has the steps for it. Come back here when the server runs.",
          ],
          device: "server",
          action: {
            label: "Open the installation guide",
            // @wc-ignore
            href: `/docs/installation/${other.id === "oracle" ? "oracle-cloud" : other.id}`,
          },
          sees: "A server that you can open a command line on.",
          fixes: [NO_CONNECTION],
          community: "nocturne",
        },
      ]
    : [];
  return {
    id: "site",
    title: "Install Nocturne on your server",
    result: "Nocturne runs, and the site is yours. It is empty for now.",
    needs: [
      "A way to run commands on the server as root",
      "A domain name, or a free one from DuckDNS",
      "For a server at home: access to your router",
    ],
    minutes: [30, 60],
    connects: ["nocturne"],
    steps: [
      ...start,
      {
        id: "server-domain",
        title: "Enter your domain name",
        body: [
          "The commands in the next steps then contain it.",
          "If you do not have a domain, make a free one at DuckDNS first.",
        ],
        device: "here",
        address: true,
        action: { label: "Open DuckDNS", href: "https://www.duckdns.org" },
        sees: "Your domain in the field, with no error below it.",
        fixes: [
          {
            problem: "The field shows an error",
            fix: "Enter only the domain, without https:// and without a slash at the end.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "server-dns",
        title: "Point the domain at your server",
        body: [
          "At your domain provider, create these two A records.",
          "If your domain is from DuckDNS, continue to the next step. The installer does this for you.",
        ],
        device: "here",
        command: records,
        sees: "Two new records in the list of your domain provider.",
        fixes: [
          {
            problem: "I do not know the IP address",
            fix: "The page of your server provider shows it as the public IP address.",
          },
          {
            problem: "My domain is at Cloudflare",
            fix: "Turn the proxy off for both records. The cloud beside each record is then gray.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "server-ports",
        title: "Open ports 80 and 443",
        body: [
          "Browsers use these two ports to reach Nocturne.",
          "If the server is at home, forward both ports on your router to the server.",
        ],
        device: "here",
        sees: "Both ports in the list of your router or your server provider.",
        fixes: [
          {
            problem: "I cannot find the setting",
            fix: "Search for the name of your router and the words “port forwarding”.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "server-download",
        title: "Download the installer",
        body: ["Connect to your server. Then copy this command and run it."],
        device: "server",
        command: download,
        sees: "A new line for the next command, with no error above it.",
        fixes: [
          {
            problem: "The server does not know curl",
            fix: "Install the package curl on the server. Then run the command again.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "server-run",
        title: "Run the installer",
        body: [
          "It installs all the parts that Nocturne needs. It can wait 10 minutes for the domain.",
          "Stay here until it finishes. In the next step, you create your account at once.",
        ],
        device: "server",
        command: run,
        sees: "The word Done, and an instance key below it. Keep this window open.",
        fixes: [
          again,
          {
            problem: "It waits for DNS",
            fix: "New records can need some time. The server continues to wait by itself, so you can take a break.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "server-claim",
        title: "Open your site now and create your account",
        body: [
          "Do this step before you take a break. The first person who opens a new site can create the owner account.",
        ],
        device: "here",
        picture: { kind: "screenshot", id: "first-run", result: true },
        action: { label: "Open my site", path: "/" },
        sees: "Your new Nocturne, with you as the owner. It is empty, and that is correct.",
        fixes: [
          {
            problem: "The browser shows a security warning",
            fix: "The certificate is possibly not ready. Wait 5 minutes and open the page again.",
          },
          again,
        ],
        community: "nocturne",
      },
      {
        id: "server-key",
        title: "Save the instance key",
        body: [
          "Put it in your password manager. You need it if you lose access to your site.",
          "Do not enter it in this guide.",
        ],
        device: "here",
        sees: "The key in your password manager.",
        fixes: [
          {
            problem: "I closed the window",
            fix: "The key is also in the file /opt/nocturne/.env on your server.",
          },
        ],
        community: "nocturne",
      },
    ],
  };
}

function nightscoutChapter(): Chapter {
  return {
    id: "side-by-side",
    title: "Copy your data from Nightscout",
    result: "Both sites show the same glucose. Nightscout stays on, and no app changes.",
    needs: ["The address of your Nightscout site", "Its API secret"],
    minutes: [5, 10],
    glucose: true,
    connects: ["nightscout"],
    steps: [
      {
        id: "ns-address",
        title: "Connect Nocturne to Nightscout",
        body: [
          "Enter the address of your Nightscout site and its API secret.",
          "Nocturne only reads from Nightscout. It does not change or delete the data there.",
        ],
        device: "here",
        action: { label: "Open the Nightscout connector", path: "/settings/connectors/nightscout" },
        sees: "A message that the connection works.",
        fixes: [
          {
            problem: "I do not know the API secret",
            fix: "It is the password that you chose for Nightscout. The person or the service that runs your Nightscout can also have it.",
          },
          {
            problem: "The address is not accepted",
            fix: "Copy the address from the browser while Nightscout is open. Remove all the text after the domain.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "ns-enable",
        title: "Switch the connection on",
        body: ["Nocturne then reads from Nightscout each 5 minutes."],
        device: "here",
        action: { label: "Open the Nightscout connector", path: "/settings/connectors/nightscout" },
        sees: "The switch is on.",
        fixes: [
          {
            problem: "I cannot switch it on",
            fix: "Go back one step and save the address and the secret again.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "ns-compare",
        title: "Compare the two sites",
        body: ["Open both sites. Look at the glucose number and at the time below it."],
        device: "here",
        picture: { kind: "screenshot", id: "dashboard-overview", result: true },
        action: { label: "Open my Nocturne", path: "/" },
        sees: "The same number on both sites, or numbers that are a few minutes apart.",
        fixes: [NO_READING_YET],
        community: "nocturne",
      },
    ],
  };
}

function lookStep(id: string): Step {
  return {
    id,
    title: "Look for the first reading",
    body: ["A new reading usually comes each 5 minutes, so it is not there at once."],
    device: "here",
    picture: { kind: "screenshot", id: "dashboard-overview", result: true },
    action: { label: "Open my Nocturne", path: "/" },
    sees: "A glucose number in Nocturne, with the time of the reading.",
    fixes: [NO_READING_YET],
    community: "nocturne",
  };
}

function enableStep(id: string, action: { label: string; path: string }): Step {
  return {
    id,
    title: "Switch the connection on",
    body: ["The switch is at the top of the same page."],
    device: "here",
    action,
    sees: "The switch is on.",
    fixes: [
      {
        problem: "I cannot switch it on",
        fix: "Go back one step and save the user name and password again.",
      },
    ],
    community: "nocturne",
  };
}

/** A receiver and a reader keep the readings to themselves; only the app sends them. */
function appStep(app: string): Step {
  return {
    id: "glucose-app",
    title: `Set up the ${app} app on a phone`,
    body: [
      "The receiver or reader does not send its readings over the internet. The app on a phone does.",
      `Before you change something, read what ${app} says about the use of a phone.`,
    ],
    device: "wearer",
    sees: `A glucose number in the ${app} app.`,
    fixes: [
      {
        problem: "I do not want to use a phone",
        fix: "That is fine. Nocturne then cannot get the readings by itself. You can still enter values in Nocturne.",
      },
    ],
    community: "nocturne",
  };
}

function meterChapter(): Chapter {
  return {
    id: "glucose",
    title: "Enter your first value",
    result: "Your first value shows in Nocturne.",
    needs: ["The last value from your meter"],
    minutes: [2, 5],
    glucose: true,
    connects: ["glucose"],
    steps: [
      {
        id: "meter-enter",
        title: "Enter the last value from your meter",
        body: [
          "Nocturne cannot read the meter by itself, so you enter each value.",
          "You do not need a new measurement for this step.",
        ],
        device: "here",
        action: { label: "Open my Nocturne", path: "/" },
        sees: "Your value in Nocturne, with its time.",
        fixes: [
          {
            problem: "The value is not there",
            fix: "Make sure that you saved it, and that the date and the time are correct.",
          },
        ],
        community: "nocturne",
      },
    ],
  };
}

function sensorChapter(input: PlanInput): Chapter {
  const needs = (company: string) => [`Your ${company} user name and password`];
  if (input.has("glucose", "dexcom")) {
    return {
      id: "glucose",
      title: "Connect Dexcom",
      result: "Glucose shows in Nocturne.",
      needs: [
        voice(
          input,
          "Your iPhone or Android phone with the Dexcom app",
          `${input.name}'s phone with the Dexcom app`,
          "Their phone with the Dexcom app"
        ),
        "The Dexcom user name and password",
      ],
      minutes: [5, 10],
      glucose: true,
      connects: ["glucose"],
      steps: [
        input.has("phone", "none")
          ? appStep("Dexcom")
          : {
              id: "dexcom-open",
              title: "Open the Dexcom app",
              body: [
                "Make sure that it shows a number now. The sensor and its alarms stay as they are.",
              ],
              device: "wearer",
              sees: "A glucose number in the Dexcom app.",
              fixes: [
                {
                  problem: "The app shows no number",
                  fix: "The sensor is possibly warming up. Wait until the app shows a number. Then continue here.",
                },
              ],
              community: "nocturne",
            },
        {
          id: "dexcom-share",
          title: "Turn on Share in the Dexcom app",
          body: ["Share sends the readings to the Dexcom account. Nocturne reads them there."],
          device: "wearer",
          picture: { kind: "path", app: "Dexcom", path: ["Connections", "Share", "On"] },
          sees: "The word On beside Share.",
          fixes: [
            {
              problem: "Share wants a follower first",
              fix: "Invite one person, for example yourself with a different email address. Then Share can turn on.",
            },
            {
              problem: "I cannot find Share",
              fix: "Look for Connections in the menu of the app. In some versions it is on the Profile tab.",
            },
          ],
          community: "nocturne",
        },
        {
          id: "dexcom-sign-in",
          title: "Sign in to Dexcom from Nocturne",
          body: [
            "Use the account that the Dexcom app uses. Type the password only into Nocturne, not into this guide.",
          ],
          device: "here",
          picture: { kind: "screenshot", id: "connector-dexcom-credentials" },
          action: { label: "Open the Dexcom page", path: "/settings/connectors/dexcom" },
          sees: "A message that Nocturne saved the user name and password.",
          fixes: [WRONG_PASSWORD],
          community: "nocturne",
        },
        {
          id: "dexcom-enable",
          title: "Switch the connection on",
          body: ["The switch is at the top of the same page."],
          device: "here",
          picture: { kind: "screenshot", id: "connector-dexcom-enable" },
          action: { label: "Open the Dexcom page", path: "/settings/connectors/dexcom" },
          sees: "The switch is on.",
          fixes: [
            {
              problem: "I cannot switch it on",
              fix: "Go back one step and save the user name and password again.",
            },
          ],
          community: "nocturne",
        },
        lookStep("glucose-look"),
      ],
    };
  }
  if (input.has("glucose", "libre")) {
    return {
      id: "glucose",
      title: "Connect FreeStyle Libre",
      result: "Glucose shows in Nocturne.",
      needs: ["The phone with the Libre app", "A LibreLinkUp account"],
      minutes: [10, 15],
      glucose: true,
      connects: ["glucose"],
      steps: [
        ...(input.has("phone", "none") ? [appStep("Libre")] : []),
        {
          id: "libre-invite",
          title: "Invite a LibreLinkUp account",
          body: ["LibreLinkUp is the app for followers. Nocturne reads the glucose as a follower."],
          device: "wearer",
          picture: {
            kind: "path",
            app: "LibreLink",
            path: ["Connected apps", "LibreLinkUp", "Add connection"],
          },
          sees: "The name of the follower in the list.",
          fixes: [
            {
              problem: "I do not have a LibreLinkUp account",
              fix: "Install the app LibreLinkUp and create an account with a second email address.",
            },
          ],
          community: "nocturne",
        },
        {
          id: "libre-sign-in",
          title: "Sign in to LibreLinkUp from Nocturne",
          body: [
            "Use the follower account. Type the password only into Nocturne, not into this guide.",
          ],
          device: "here",
          picture: { kind: "screenshot", id: "connector-librelinkup-credentials" },
          action: { label: "Open the Libre page", path: "/settings/connectors/librelinkup" },
          sees: "A message that Nocturne saved the user name and password.",
          fixes: [WRONG_PASSWORD],
          community: "nocturne",
        },
        enableStep("libre-enable", {
          label: "Open the Libre page",
          path: "/settings/connectors/librelinkup",
        }),
        lookStep("glucose-look"),
      ],
    };
  }
  if (input.has("glucose", "meter")) return meterChapter();
  const [sensor] = selected(input, "glucose");
  const name = sensor?.title;
  const connectors = { label: "Open Connectors & apps", path: "/settings/connectors" };
  return {
    id: "glucose",
    title: name ? `Connect ${name}` : "Connect your glucose source",
    result: "Glucose shows in Nocturne.",
    needs: name ? needs(name) : ["The name of the sensor or its app"],
    minutes: [5, 10],
    glucose: true,
    connects: ["glucose"],
    steps: [
      {
        id: "source-pick",
        title: name ? `Select ${name} in Nocturne` : "Select your sensor in Nocturne",
        body: ["Nocturne shows a list with pictures. Select the one that you know."],
        device: "here",
        picture: { kind: "screenshot", id: "connect-data-source" },
        action: { label: "Open Connectors & apps", path: "/settings/connectors" },
        sees: "A page for the thing that you selected.",
        fixes: [
          NO_CONNECTION,
          {
            problem: "My sensor is not in the list",
            fix: "Nocturne possibly cannot read it yet. The text below helps you to ask a person.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "source-sign-in",
        title: "Sign in to the account of the sensor",
        body: [
          "Use the account that the app of the sensor uses. Type the password only into Nocturne, not into this guide.",
        ],
        device: "here",
        action: connectors,
        sees: "A message that Nocturne saved the user name and password.",
        fixes: [WRONG_PASSWORD],
        community: "nocturne",
      },
      enableStep("source-enable", connectors),
      lookStep("glucose-look"),
    ],
  };
}

function pumpChapter(input: PlanInput): Chapter | undefined {
  const [pump] = selected(input, "pump");
  if (!pump || pump.id === "medtrum") return undefined;
  // The pump's own cloud account: Omnipod 5 and YpsoPump report to Glooko.
  const glooko = ["omnipod-5", "omnipod-dash", "ypsopump"].includes(pump.id);
  const account = glooko ? "Glooko" : pump.title;
  return {
    id: "pump",
    title: `Connect ${pump.title}`,
    result: "Insulin shows below the glucose.",
    needs: [`The ${account} user name and password`],
    minutes: [5, 10],
    connects: ["pump"],
    steps: [
      {
        id: "pump-sign-in",
        title: `Sign in to ${account} from Nocturne`,
        body: [
          glooko
            ? "The pump sends its data to Glooko. Nocturne reads it there."
            : "Nocturne reads the pump data from the account of the maker.",
          "Nocturne only reads. It cannot change the pump.",
        ],
        device: "here",
        picture: glooko ? { kind: "screenshot", id: "connector-glooko-credentials" } : undefined,
        action: { label: "Open Connectors & apps", path: "/settings/connectors" },
        sees: "A message that Nocturne saved the user name and password.",
        fixes: [WRONG_PASSWORD],
        community: "nocturne",
      },
      {
        id: "pump-look",
        title: "Look for the first dose",
        body: ["Insulin can show later than glucose, because the pump sends it less often."],
        device: "here",
        action: { label: "Open my Nocturne", path: "/" },
        sees: "Insulin doses below the glucose graph.",
        fixes: [
          {
            problem: "There is no insulin yet",
            fix: "Look again tomorrow. Glucose works without it.",
          },
        ],
        community: "nocturne",
      },
    ],
  };
}

function aidChapter(id: AidId, name: string, input: PlanInput): Chapter {
  const moves = input.has("start", "nightscout");
  const path: Record<AidId, string[]> = {
    loop: ["Settings", "Services", "Nightscout"],
    trio: ["Settings", "Services", "Nightscout"],
    aaps: ["Config builder", "Synchronization", "NSClientV3"],
  };
  return {
    id: "aid",
    title: moves ? `Move ${name} to Nocturne` : `Connect ${name}`,
    result: moves
      ? `${name} sends its data to Nocturne. Nightscout gets no new data from it.`
      : "Glucose and insulin show in Nocturne.",
    needs: [
      voice(
        input,
        `Your phone with ${name}`,
        `${input.name}'s phone with ${name}`,
        `Their phone with ${name}`
      ),
    ],
    minutes: [10, 15],
    glucose: !moves,
    connects: ["aid"],
    steps: [
      ...(moves ? [lastViewers(name)] : []),
      {
        id: "aid-token",
        title: `Create a token for ${name}`,
        body: [
          `A token is a password for one app. Nocturne shows it one time, so keep the page open.`,
        ],
        device: "here",
        picture:
          id === "aaps"
            ? { kind: "screenshot", id: "uploader-setup-aaps" }
            : {
                kind: "screenshot",
                id: id === "loop" ? "uploader-setup-loop" : "uploader-setup-trio",
              },
        // @wc-ignore
        action: { label: `Open the ${name} page`, path: `/settings/connectors?connect=${id}` },
        sees: "An address and a token, each with a button to copy it.",
        fixes: [
          {
            problem: "I closed the page before I copied the token",
            fix: "Create a new token. The old one does nothing, and you can delete it.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "aid-open",
        title: `Open the Nightscout settings in ${name}`,
        body: [
          `${name} uses the word Nightscout for this connection. It is also the correct place for Nocturne.`,
          `This changes only where ${name} sends a copy of its data. It does not change how ${name} works.`,
        ],
        device: "wearer",
        picture: { kind: "path", app: name, path: path[id] },
        sees: "A field for a web address and a field for a secret or a token.",
        fixes: [
          {
            problem: "I cannot find the settings",
            fix: `The menu can be different in your version of ${name}. Its own documentation shows each version.`,
          },
        ],
        community: id,
      },
      {
        id: "aid-enter",
        title: "Enter the address and the token",
        body: [
          moves
            ? "Replace the Nightscout address with your Nocturne address. Replace the secret with the token."
            : "Enter your Nocturne address, and the token as the secret. Then save.",
        ],
        device: "wearer",
        picture: {
          kind: "path",
          app: name,
          path: [path[id][2]],
          fields: [
            { label: "Address", value: docsSite.shown },
            { label: "Secret or token", value: "The token from Nocturne" },
          ],
        },
        sees: `${name} accepts the two values and shows no error.`,
        calm: `This step changes only where ${name} sends a copy of its data. You can go back at any time.`,
        fixes: [
          {
            problem: "I want to go back",
            fix: moves
              ? "Enter the old Nightscout address and secret again. Nightscout then gets the data as before."
              : `Delete the address in ${name}. It then sends no copy, as before.`,
          },
          {
            problem: "The app says that the secret is wrong",
            fix: "Copy the token again. A space before or after it is a frequent cause.",
          },
        ],
        community: id,
      },
      {
        id: "aid-check",
        title: `Check that ${name} reaches Nocturne`,
        body: [`Find ${name} in the list of connections. The first data can need 10 minutes.`],
        device: "here",
        action: { label: "Open Connectors & apps", path: "/settings/connectors" },
        sees: `${name} in the list, with the word Active.`,
        fixes: [
          {
            problem: `${name} is not in the list`,
            fix: `Wait 10 minutes. Then open ${name} on the phone one time and look again.`,
          },
        ],
        community: "nocturne",
      },
      ...(moves ? [] : [lookStep("aid-look")]),
    ],
  };
}

/** Someone who still looks at Nightscout sees an old number after a sender moves. */
function lastViewers(name: string): Step {
  return {
    id: "aid-viewers",
    title: "Does anyone still look at Nightscout?",
    body: [
      `After this part, Nightscout gets no new data from ${name}. A person who still looks at it sees an old number.`,
      "Think of family, school, a care team, and old phones or tablets.",
    ],
    device: "here",
    sees: "",
    answers: { yes: "Nobody uses it now", no: "Someone still uses it" },
    calm: "Nothing changed yet. Move that person first, then come back.",
    fixes: [
      {
        problem: "A person still opens Nightscout",
        fix: "Invite them to Nocturne in Sharing & privacy. Make sure that they see glucose there. Then continue here.",
      },
      {
        problem: "A clock or an app still uses Nightscout",
        fix: "Enter your Nocturne address in it. If you need it to stay on Nightscout, stop here. The setup works as it is.",
      },
    ],
    community: "nocturne",
  };
}

function displayChapters(input: PlanInput): Chapter[] {
  const moves = input.has("start", "nightscout");
  const phone = input.has("places", "phone");
  const bed = input.has("places", "bed");
  const browser =
    input.has("displays", "browser") || (phone && !input.has("displays", "loopfollow"));
  const clock = input.has("displays", "clock") || (bed && !input.has("displays", "sugarpixel"));
  const readToken = (app: string, id: string): Step => ({
    id,
    title: `Create a token for ${app}`,
    body: [
      `Name it ${app}. With one token for each app, you can stop one app and keep the others.`,
    ],
    device: "here",
    picture: { kind: "screenshot", id: "connections-add" },
    action: { label: "Open Connectors & apps", path: "/settings/connectors" },
    sees: "A token with a button to copy it.",
    fixes: [
      {
        problem: "I closed the page before I copied the token",
        fix: "Create a new token. The old one does nothing, and you can delete it.",
      },
    ],
    community: "nocturne",
  });
  return [
    ...(phone && input.has("displays", "loopfollow")
      ? [
          {
            id: "loopfollow",
            title: moves ? "Move LoopFollow to Nocturne" : "Connect LoopFollow",
            result: "LoopFollow shows the glucose from Nocturne.",
            needs: ["The iPhone that has LoopFollow"],
            minutes: [5, 10],
            connects: ["loopfollow"],
            steps: [
              readToken("LoopFollow", "loopfollow-token"),
              {
                id: "loopfollow-enter",
                title: "Enter the address and the token in LoopFollow",
                body: ["LoopFollow uses the word Nightscout for this connection."],
                device: "follower",
                picture: {
                  kind: "path",
                  app: "LoopFollow",
                  path: ["Settings", "Nightscout"],
                  fields: [
                    { label: "URL", value: docsSite.shown },
                    { label: "Token", value: "The token from Nocturne" },
                  ],
                },
                sees: "A glucose number and its time in LoopFollow.",
                fixes: [
                  {
                    problem: "LoopFollow shows an old number",
                    fix: "Close the app and open it again. Then look at the time of the reading.",
                  },
                ],
                community: "nocturne",
              } satisfies Step,
            ],
          } satisfies Chapter,
        ]
      : []),
    ...(phone && browser
      ? [
          {
            id: "browser",
            title: "Open Nocturne on your phone",
            result: "You can see the glucose on your phone.",
            needs: ["Your own phone"],
            minutes: [2, 5],
            connects: ["browser"],
            steps: [
              {
                id: "browser-open",
                title: "Open your site on the phone and sign in",
                body: [
                  "If you read this on a computer, show the code below and point the phone camera at it.",
                ],
                device: "viewer",
                action: { label: "Open my Nocturne", path: "/" },
                sees: "The glucose number on the phone.",
                fixes: [
                  {
                    problem: "The phone does not accept my passkey",
                    fix: "Use the button to sign in with a different device. Then follow the message on the screen.",
                  },
                ],
                community: "nocturne",
              },
            ],
          } satisfies Chapter,
        ]
      : []),
    ...(bed && input.has("displays", "sugarpixel")
      ? [
          {
            id: "sugarpixel",
            title: moves ? "Move Sugarpixel to Nocturne" : "Connect Sugarpixel",
            result: "Sugarpixel shows the glucose from Nocturne.",
            needs: ["The Sugarpixel", "The phone that you used to configure it"],
            minutes: [5, 10],
            connects: ["sugarpixel"],
            steps: [
              readToken("Sugarpixel", "sugarpixel-token"),
              {
                id: "sugarpixel-enter",
                title: "Enter the address and the token in the Sugarpixel app",
                body: [
                  "Select Nightscout as the source. It is also the correct choice for Nocturne.",
                ],
                device: "viewer",
                picture: {
                  kind: "path",
                  app: "Sugarpixel",
                  path: ["Settings", "Data source", "Nightscout"],
                  fields: [
                    { label: "Address", value: docsSite.shown },
                    { label: "Token", value: "The token from Nocturne" },
                  ],
                },
                sees: "The glucose number on the Sugarpixel.",
                fixes: [
                  {
                    problem: "The Sugarpixel shows no number",
                    fix: "Disconnect its power for 10 seconds. Then connect it again and wait 5 minutes.",
                  },
                ],
                community: "nocturne",
              } satisfies Step,
            ],
          } satisfies Chapter,
        ]
      : []),
    ...(bed && clock
      ? [
          {
            id: "clock",
            title: "Put a clock beside the bed",
            result: "A screen beside the bed shows the glucose.",
            needs: ["A spare phone or tablet, and its charger"],
            minutes: [5, 10],
            connects: ["clock"],
            steps: [
              {
                id: "clock-make",
                title: "Make a clock in Nocturne",
                body: ["Select New Clock and save it. You can change how it looks later."],
                device: "here",
                picture: { kind: "screenshot", id: "clock-list" },
                action: { label: "Open Clock", path: "/clock" },
                sees: "Your clock in the list.",
                fixes: [NO_CONNECTION],
                community: "nocturne",
              },
              {
                id: "clock-open",
                title: "Open the clock on the spare screen",
                body: [
                  "On your clock, select Set up a screen. Then point the camera of the spare phone or tablet at the code.",
                  "This link opens without a sign-in, so give it only to people that you trust.",
                ],
                device: "bedside",
                picture: { kind: "screenshot", id: "clock-example", result: true },
                sees: "A large glucose number that fills the screen.",
                fixes: [
                  {
                    problem: "The screen turns off",
                    fix: "Connect the charger. Then set the longest screen time in the settings of that device.",
                  },
                ],
                community: "nocturne",
              },
            ],
          } satisfies Chapter,
        ]
      : []),
  ];
}

function peopleChapter(input: PlanInput): Chapter | undefined {
  const people = selected(input, "people").filter((option) => option.id !== "nobody");
  if (people.length === 0) return undefined;
  return {
    id: "people",
    title: "Invite the other people",
    result: "Each person can sign in with their own account.",
    needs: ["A way to send each person a link"],
    minutes: [2, 5],
    connects: ["people"],
    steps: [
      {
        id: "people-invite",
        title: "Create an invite link for each person",
        body: [
          "For each person, select what they can do. A Viewer can only look.",
          "Send the link only to that person, not to a group.",
        ],
        device: "here",
        picture: { kind: "screenshot", id: "sharing-invite-card" },
        action: { label: "Open Sharing & privacy", path: "/settings/members" },
        sees: "A link that you can copy and send.",
        fixes: [
          {
            problem: "The link does not work for them",
            fix: "A link works for 7 days and one time. Create a new one and send it again.",
          },
        ],
        community: "nocturne",
      },
    ],
  };
}

function nightscoutOffChapter(): Chapter {
  return {
    id: "ns-off",
    title: "Turn Nightscout off",
    result: "You use only Nocturne.",
    needs: ["The address of Nightscout and its API secret", "Access to the place where it runs"],
    minutes: [15, 30],
    optional: true,
    connects: [],
    steps: [
      {
        id: "ns-history",
        title: "Import your older data",
        body: [
          "The import only reads from Nightscout. It runs on the server, so you can close the page.",
        ],
        device: "here",
        action: { label: "Open Move from Nightscout", path: "/settings/migration" },
        sees: "The import in the History tab, with its result.",
        fixes: [
          {
            problem: "The import is slow",
            fix: "Years of data can need some hours. Come back tomorrow.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "ns-check",
        title: "Check that nothing uses Nightscout",
        body: [
          "Open the Status tab. Then make sure that each of your apps shows Active in Nocturne.",
        ],
        device: "here",
        action: { label: "Open Move from Nightscout", path: "/settings/migration" },
        sees: "The words Safe to disconnect.",
        fixes: [
          {
            problem: "It says Not ready",
            fix: "The page lists the reasons. Nightscout can stay on until each one is gone.",
          },
        ],
        community: "nocturne",
      },
      {
        id: "ns-stop",
        title: "Keep a copy, then stop Nightscout",
        body: ["Export the Nightscout database first. The guide has the steps in order."],
        device: "here",
        action: {
          label: "Open the migration guide",
          href: "/docs/migrating-from-nightscout",
        },
        sees: "Nocturne still shows new readings 10 minutes later.",
        calm: "Keep the copy of the database. With it, you can start Nightscout again.",
        fixes: [
          {
            problem: "I want Nightscout back, or the readings stopped",
            fix: "Start Nightscout again. Then look for an app that still uses the old address.",
          },
        ],
        community: "nocturne",
      },
    ],
  };
}

/** SAMPLE rules. #7963 has the real ones. */
export function buildPlan(input: PlanInput): Plan {
  const nightscout = input.has("start", "nightscout");
  const aid = aidOf(input);
  const [runner] = aid ? selected(input, "runner") : [];
  const [sensor] = selected(input, "glucose");
  const [pump] = selected(input, "pump");
  const covered: Plan["covered"] = [];
  const notYet: Plan["notYet"] = [];

  if (runner && sensor) {
    covered.push({
      title: sensor.title,
      logo: sensor.logo,
      reason: `${runner.title} sends these readings. You do not need to connect ${sensor.title}.`,
    });
  } else if (nightscout && sensor && sensor.id !== "meter") {
    covered.push({
      title: sensor.title,
      logo: sensor.logo,
      reason: `Nightscout has these readings for now. A later part connects ${sensor.title} directly.`,
    });
  }
  if (runner && pump) {
    covered.push({
      title: pump.title,
      logo: pump.logo,
      reason: `${runner.title} runs the pump and sends its insulin data.`,
    });
  } else if (pump?.id === "medtrum") {
    notYet.push({
      title: pump.title,
      logo: pump.logo,
      reason: "Nocturne cannot read this pump yet. Glucose works without it.",
    });
  }
  if (sensor?.id === "meter") {
    notYet.push({
      title: "Test strips",
      reason: "Nocturne cannot read the meter by itself. You can enter each value in Nocturne.",
    });
  }
  if (input.has("insulin", "pen")) {
    covered.push({
      title: "Pen or syringe",
      reason: "There is nothing to connect. You can enter doses in Nocturne.",
    });
  }
  if (input.has("places", "computer")) {
    covered.push({ title: "Computer", reason: "Open your Nocturne site in the browser." });
  }

  const byHand = nightscout && sensor?.id === "meter";
  const direct = aid ? [] : [byHand ? undefined : sensorChapter(input), pumpChapter(input)];
  const aidPart = aid && runner ? [aidChapter(aid, runner.title, input)] : [];
  const people = peopleChapter(input);
  const followers = [...displayChapters(input), ...(people ? [people] : [])];

  const chapters = nightscout
    ? // Followers move before senders, and Nightscout stays on until the end.
      [
        siteChapter(input),
        nightscoutChapter(),
        ...followers,
        ...aidPart,
        ...direct.map((chapter) => chapter && { ...chapter, glucose: false }),
        nightscoutOffChapter(),
      ]
    : [siteChapter(input), ...direct, ...aidPart, ...followers];

  return { chapters: chapters.filter((chapter) => chapter !== undefined), covered, notYet };
}

/** The picture of the setup. It has an empty place for each part that has no answer yet. */
export function buildPicture(input: PlanInput): SetupPictureModel {
  const node = (id: string, option: Option, detail?: string): PictureNode => ({
    id,
    title: option.title,
    detail,
    logo: option.logo,
    icon: option.icon,
  });
  const aid = aidOf(input);
  const [runner] = aid ? selected(input, "runner") : [];
  const [sensor] = selected(input, "glucose");
  const [pump] = selected(input, "pump");
  const parts = [
    ...(sensor ? [node("glucose", sensor)] : []),
    ...(pump ? [node("pump", pump)] : []),
  ];
  const sends: PictureNode[] = [
    ...(runner ? [node("aid", runner)] : parts),
    ...(input.has("insulin", "pen")
      ? [{ id: "pen", title: "Pen or syringe", detail: "You enter the doses", icon: Pen }]
      : []),
    ...(input.has("start", "nightscout")
      ? [{ id: "nightscout", title: "Nightscout", detail: "Stays on", logo: "nightscout.png" }]
      : []),
  ];
  if (!sensor) sends.unshift({ id: "empty-in", title: "Glucose", icon: Droplet, empty: true });

  const phone = input.has("places", "phone");
  const bed = input.has("places", "bed");
  const shows: PictureNode[] = [];
  if (phone && input.has("displays", "loopfollow")) {
    shows.push({ id: "loopfollow", title: "LoopFollow", detail: "On a phone", icon: Smartphone });
  }
  if (phone && (input.has("displays", "browser") || !input.has("displays", "loopfollow"))) {
    shows.push({ id: "browser", title: "Your phone", icon: Smartphone });
  }
  if (bed && input.has("displays", "sugarpixel")) {
    shows.push({
      id: "sugarpixel",
      title: "Sugarpixel",
      detail: "Beside the bed",
      icon: RadioReceiver,
    });
  }
  if (bed && (input.has("displays", "clock") || !input.has("displays", "sugarpixel"))) {
    shows.push({
      id: "clock",
      title: "Clock",
      detail: "Beside the bed",
      icon: TabletSmartphone,
    });
  }
  if (input.has("places", "computer")) {
    shows.push({ id: "computer", title: "Computer", icon: Laptop });
  }
  const people = selected(input, "people").filter((option) => option.id !== "nobody");
  if (people.length > 0) {
    shows.push({
      id: "people",
      title: people.length === 1 ? people[0].title : "Other people",
      detail: people.length === 1 ? undefined : people.map((option) => option.title).join(", "),
      icon: Users,
    });
  }
  if (shows.length === 0) {
    shows.push({
      id: "empty-out",
      title: "Where you see it",
      icon: MonitorSmartphone,
      empty: true,
    });
  }
  return { through: runner ? parts : [], sends, shows };
}
