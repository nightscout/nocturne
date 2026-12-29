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
  Fix,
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
  /** The ids of the finished steps. */
  done: string[];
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

const NO_CONNECTION: Fix = {
  problem: "The page does not open",
  fix: "Make sure that this device is online. Then open the page again.",
};
const WRONG_PASSWORD: Fix = {
  problem: "The name or the password is not accepted",
  fix: "Sign in to the app of that company with the same name and password. If that works, type them again here.",
};
const NO_READING_YET: Fix = {
  problem: "There is no number yet",
  fix: "Wait 10 minutes and look again. A new reading usually comes each 5 minutes.",
};
const SIGN_IN_AGAIN: Fix = {
  problem: "Nocturne wants me to sign in again",
  fix: "That is normal on a new site. Use the account that you made when you signed up.",
};

/** What gives a new site its first reading, and where Nocturne's own setup lists it. */
interface Source {
  /** `none` is a meter, or a sensor that the person does not know yet. */
  kind: "cloud" | "app" | "nightscout" | "none";
  id: string;
  title: string;
  /** The label in Nocturne's setup. */
  label: string;
}

function sourceOf(input: PlanInput): Source {
  if (input.has("start", "nightscout")) {
    return { kind: "nightscout", id: "nightscout", title: "Nightscout", label: "Nightscout" };
  }
  const aid = aidOf(input);
  if (aid) {
    const title = selected(input, "runner")[0]?.title ?? "";
    return { kind: "app", id: aid, title, label: title };
  }
  const [sensor] = selected(input, "glucose");
  if (!sensor || sensor.id === "meter") {
    return { kind: "none", id: sensor?.id ?? "unknown", title: "", label: "" };
  }
  const label = sensor.id === "medtronic" ? "Medtronic CareLink" : sensor.title;
  return { kind: "cloud", id: sensor.id, title: sensor.title, label };
}

const hostingOf = (input: PlanInput) =>
  input.has("hosting", "self-host") ? "self-host" : "managed";

/** Nocturne's own setup runs one time, so its step tells which source the site started with. */
const setupStep = (input: PlanInput, source: string) => `site-setup:${hostingOf(input)}:${source}`;

function madeWith(input: PlanInput): string[] {
  const start = setupStep(input, "");
  return input.done.filter((id) => id.startsWith(start)).map((id) => id.slice(start.length));
}

function existingSiteChapter(): Chapter {
  return {
    id: "site",
    title: "Tell the guide where your site is",
    result: "The buttons in this guide open your own Nocturne.",
    needs: ["The address of your Nocturne site"],
    minutes: [1, 2],
    connects: ["nocturne"],
    steps: [addressStep("own")],
  };
}

function addressStep(site: string): Step {
  return {
    id: `site-address:${site}`,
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

/** The preparation outside Nocturne. Nothing here needs an account, and each step can wait. */
function readyChapter(input: PlanInput, source: Source): Chapter {
  const server = input.has("hosting", "self-host");
  const own = sourceReady(input, source);
  return {
    id: "ready",
    title: "Get ready",
    result: server ? `${own.result} The server is ready too.` : own.result,
    needs: [
      ...own.needs,
      ...(server ? [...serverNeeds(input), "A domain name, or a free one from DuckDNS"] : []),
    ],
    minutes: server ? [20, 40] : [5, 10],
    readies:
      source.kind === "nightscout" ? ["nightscout"] : [source.kind === "app" ? "aid" : "glucose"],
    connects: [],
    steps: [...own.steps, ...(server ? serverReadySteps(input) : [])],
  };
}

function serverNeeds(input: PlanInput): string[] {
  const [server] = selected(input, "server");
  if (server?.id === "oracle") return ["Time to create a free server at Oracle Cloud"];
  return [
    server === undefined || server.id === "linux"
      ? "A server that you can run commands on as root"
      : `Access to ${server.title}`,
    "For a server at home: access to your router",
  ];
}

/** Without a phone, the first step puts the app on one. */
function phoneForSensor(app: string, input: PlanInput): string {
  return input.has("phone", "none") ? `A phone that can have ${app}` : phoneWith(app, input);
}

function phoneWith(app: string, input: PlanInput): string {
  return voice(
    input,
    `Your phone with ${app}`,
    `${input.name}'s phone with ${app}`,
    `Their phone with ${app}`
  );
}

function sourceReady(
  input: PlanInput,
  source: Source
): Pick<Chapter, "result" | "needs" | "steps"> {
  switch (source.id) {
    case "nightscout":
      return {
        result: "You have the address of Nightscout, and its secret if it has one.",
        needs: ["Access to your Nightscout site"],
        steps: [
          {
            id: "ns-find",
            title: "Copy the address of your Nightscout",
            body: [
              "Open Nightscout in the browser and copy the address. Nightscout stays on, and nothing changes there.",
            ],
            device: "here",
            sees: "The address, in a note or in your password manager.",
            fixes: [
              {
                problem: "I do not know the address",
                fix: "Look in the app that shows your Nightscout. Its settings contain the address.",
              },
            ],
            community: "nocturne",
          },
          {
            id: "ns-secret",
            title: "Find the API secret of Nightscout",
            body: [
              "It is the password that you chose for Nightscout. Nocturne wants it only if your site is not open to read.",
              "Do not enter it in this guide.",
            ],
            device: "here",
            sees: "The API secret, or a site that shows glucose without a password.",
            fixes: [
              {
                problem: "I do not know the API secret",
                fix: "The person or the service that runs your Nightscout can have it.",
              },
            ],
            community: "nocturne",
          },
        ],
      };
    case "dexcom":
      return {
        result: "Share is on, and you have the Dexcom user name and password beside you.",
        needs: [phoneForSensor("the Dexcom app", input), "The Dexcom user name and password"],
        steps: [...dexcomPhoneSteps(input), accountStep("dexcom", "Dexcom")],
      };
    case "libre":
      return {
        result: "Libre shares the readings, and you have the LibreLinkUp account beside you.",
        needs: [phoneForSensor("the Libre app", input), "A second email address for LibreLinkUp"],
        steps: [...librePhoneSteps(input)],
      };
    case "eversense":
      return {
        result: "You have an Eversense NOW account that shows the glucose.",
        needs: [phoneForSensor("the Eversense app", input), "An Eversense NOW account"],
        steps: [
          {
            id: "eversense-now",
            title: "Invite an Eversense NOW account",
            body: [
              "Eversense NOW is the app for followers. Nocturne reads the glucose as a follower.",
              "Keep the email address and the password of that account beside you.",
            ],
            device: "wearer",
            sees: "A glucose number in the Eversense NOW app.",
            fixes: [
              {
                problem: "There is no number",
                fix: "Open Eversense NOW and accept the invitation. Then wait 10 minutes.",
              },
            ],
            community: "nocturne",
          },
        ],
      };
    case "loop":
    case "trio":
    case "aaps":
      return {
        result: `The phone with ${source.title} is beside you.`,
        needs: [phoneWith(source.title, input)],
        steps: [
          {
            id: `aid-phone:${source.id}`,
            title: `Have the phone with ${source.title} beside you`,
            body: [
              `Nocturne makes an address and a key for ${source.title}. You enter them on that phone.`,
              `${source.title} and the pump continue to work as they do now.`,
            ],
            device: "wearer",
            sees: `A glucose number in ${source.title}.`,
            fixes: [
              {
                problem: `${source.title} shows no number`,
                fix: `Wait until ${source.title} works as usual. Its own documentation has help. Then continue here.`,
              },
            ],
            community: AID_IDS.find((id) => id === source.id) ?? "nocturne",
          },
        ],
      };
    case "meter":
      return {
        result: "You have the last value from the meter.",
        needs: ["The meter"],
        steps: [
          {
            id: "meter-find",
            title: "Have the meter beside you",
            body: [
              "You enter its last value in Nocturne later. You do not need a new measurement.",
            ],
            device: "here",
            sees: "The last value, in the memory of the meter.",
            fixes: [
              {
                problem: "The memory is empty",
                fix: "That is fine. You can enter a value on a later day.",
              },
            ],
            community: "nocturne",
          },
        ],
      };
    case "unknown":
      return {
        result: "You know the name of the sensor.",
        needs: ["The phone or the receiver that shows the glucose"],
        steps: [
          {
            id: "source-find",
            title: "Find the name of the sensor",
            body: [
              "Look at the app or the receiver that shows the glucose now.",
              "If you find the name, select it in My plan, below Change an answer. The guide then has more exact steps.",
            ],
            device: "wearer",
            sees: "A name, for example Dexcom or FreeStyle Libre.",
            fixes: [
              {
                problem: "I cannot find a name",
                fix: "Look at the box of the sensor. You can also continue, because Nocturne shows a list with pictures.",
              },
            ],
            community: "nocturne",
          },
        ],
      };
    default:
      return {
        result: `You have the ${source.label} user name and password beside you.`,
        needs: [`The ${source.label} user name and password`],
        steps: [accountStep(source.id, source.label)],
      };
  }
}

function accountStep(id: string, company: string): Step {
  return {
    id: `${id}-account`,
    title: `Find the ${company} user name and password`,
    body: [
      "It is the account that the app of the sensor uses. Do not enter the password in this guide.",
    ],
    device: "here",
    sees: "The user name and the password, on paper or in your password manager.",
    fixes: [
      {
        problem: "I do not know the password",
        fix: `The sign-in page of ${company} can send you a new one. If you change it, sign in to the app again.`,
      },
    ],
    community: "nocturne",
  };
}

/** The part that makes the site and goes through Nocturne's own setup, in one sitting. */
function siteChapter(input: PlanInput, source: Source): Chapter {
  const server = input.has("hosting", "self-host");
  const connects = source.kind !== "none";
  const account: Record<Source["kind"], string[]> = {
    cloud: [
      source.id === "libre"
        ? "The LibreLinkUp email address and password"
        : `The ${source.label} user name and password`,
    ],
    app: [phoneWith(source.title, input)],
    nightscout: ["The address of Nightscout, and its API secret if it has one"],
    none: [],
  };
  return {
    id: "site",
    title: connects ? `Create your site and connect ${source.title}` : "Create your site",
    result: connects
      ? `Your site is ready, and ${source.title} is connected to it.`
      : "Your site is ready.",
    needs: [
      input.self
        ? "Your own phone or computer"
        : "Your own phone or computer, for your own sign-in",
      ...(server ? [] : ["An email address"]),
      ...account[source.kind],
      ...(server ? [] : ["For a provider that charges: a payment card"]),
    ],
    minutes: server ? [30, 60] : [10, 20],
    flows: true,
    readies: ["nocturne"],
    connects: [],
    steps: [
      ...(server ? serverSteps(input) : providerSteps(input)),
      ...setupSteps(input, source),
      ...(server ? [] : [addressStep("managed")]),
    ],
  };
}

function providerSteps(input: PlanInput): Step[] {
  return [
    {
      id: "site-provider",
      title: "Choose a provider",
      body: [
        "A provider runs Nocturne for you and stores the glucose data. The page lists them, with a link to each one.",
        "Look at the price before you sign up. For example, nocturne.run starts at US$5 a month.",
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
        ...ownDevice(input),
        "The name becomes a part of the address. Other people can see it, so you can leave out a full name.",
      ],
      device: "here",
      sees: "Your new site, with the question “Who is Nocturne for?”",
      fixes: [
        {
          problem: "The name is already used",
          fix: "Add a word or a number to it, then try again.",
        },
        {
          problem: "The page wants a passkey",
          fix: "A passkey is the usual unlock of this device, for example your face or a PIN. Follow the message on the screen.",
        },
        {
          problem: "I see the page of the provider, not my site",
          fix: "Look for a button that opens your site. It has the address of the site on it.",
        },
      ],
      community: "nocturne",
    },
  ];
}

/** The sign-in belongs to the device, so a parent does not make it on the child's phone. */
function ownDevice(input: PlanInput): string[] {
  return input.self
    ? []
    : [
        input.name
          ? `Use your own phone or computer, not ${input.name}'s phone. The sign-in belongs to the device that you use now.`
          : "Use your own phone or computer, not their phone. The sign-in belongs to the device that you use now.",
      ];
}

/** SAMPLE: the answers for the screens of Nocturne's first-run setup, in its order. */
function setupSteps(input: PlanInput, source: Source): Step[] {
  const moves = source.kind === "nightscout";
  const who = input.has("who", "caregiver")
    ? "“Someone I care for”. Add the name if you want."
    : input.has("who", "helper")
      ? "“I'm setting it up for someone else”"
      : "“Me”";
  const units = {
    asks: "Glucose units and time",
    answer: moves
      ? "Nocturne fills this in from Nightscout. Make sure that the unit is the one that your app shows."
      : "Select the unit that your meter or sensor app shows. Then check the time zone.",
  };
  const start = [
    { asks: "Who is Nocturne for?", answer: who },
    {
      asks: "How are you arriving?",
      answer: moves
        ? voice(
            input,
            "“Migrate my Nightscout data”",
            `“Migrate ${input.name}'s Nightscout data”`,
            "“Migrate Nightscout data”"
          )
        : "“Start with a blank slate”",
    },
  ];
  const end = {
    asks: "You are in.",
    answer: "“Continue setting up”. Nocturne then saves that this setup is finished.",
  };
  const list = {
    cloud: [
      ...start,
      units,
      { asks: "Connect a data source", answer: `“${source.label}”, below “Cloud services”` },
      { asks: "Configure your connection", answer: configure(source) },
      end,
    ],
    app: [
      ...start,
      units,
      { asks: "Connect a data source", answer: `“${source.label}”, below “Phone apps”` },
    ],
    nightscout: [
      ...start,
      {
        asks: "Point us at your Nightscout",
        answer: "The address, and the API secret if Nocturne wants it. Then select “Start import”.",
      },
      units,
      {
        asks: "Bringing your history across",
        answer:
          "Keep the Nocturne page open until the dashboard opens. Older data then continues on the server.",
      },
    ],
    none: [...start, units, { asks: "Connect a data source", answer: "“Skip for now”" }, end],
  }[source.kind];
  const body = [
    "Your new site starts with some questions. Nocturne asks some of this again, because the guide does not send your answers.",
    "Keep this page open too, and go back to it for each answer. You can also print it.",
  ];
  const sees = {
    cloud:
      "The words “You are in.” Select “Continue setting up”, then come back here. The first reading comes next.",
    app: "“Nocturne URL” and “API key”, each with a button to copy it. Keep the page open.",
    nightscout:
      "The Nocturne dashboard, or the words “Your data is home.” Come back here then. Older data can still be on its way.",
    none: "The words “You are in.” Select “Continue setting up”, then come back here.",
  }[source.kind];
  const setup: Step = {
    id: setupStep(input, source.id),
    title: "Go through the setup in Nocturne",
    body,
    device: "here",
    // A hosted site gets its address in this part, so the button is there only on a later visit.
    action: docsSite.host ? { label: "Open my site", path: "/" } : undefined,
    asked: list,
    sees,
    calm: "Nothing is lost. Your site keeps the answers that you already saved.",
    fixes: [],
    stops: setupStops(source),
    community: "nocturne",
  };
  if (source.kind !== "app") return [setup];
  const aid = AID_IDS.find((id) => id === source.id) ?? "loop";
  return [
    setup,
    ...aidPhoneSteps(aid, source.title, false, {
      address: "The Nocturne URL from the setup",
      secret: "The API key from the setup",
    }),
    {
      id: `site-finish:${hostingOf(input)}:${source.id}`,
      title: "Finish the setup in Nocturne",
      body: [
        `Go back to the page that you kept open. It waits for the first data from ${source.title}.`,
        "When it says “Receiving data”, select “Continue to dashboard”. Then select “Continue setting up”.",
      ],
      device: "here",
      sees: "The words “You are in.”, and then a list of more things to set up. Come back here then.",
      fixes: [
        {
          problem: "It still says “Waiting for data”",
          fix: `Open ${source.title} on the phone one time. Then wait 10 minutes.`,
        },
        {
          problem: "I closed the page",
          fix: "Open your site again. If the setup starts again, give the same answers and make a new key.",
        },
      ],
      community: "nocturne",
    },
  ];
}

function configure(source: Source): string {
  switch (source.id) {
    case "dexcom":
      return "The Dexcom user name, the password and the server, US or EU. Then select “Connect”.";
    case "libre":
      return "The LibreLinkUp email address, the password and the region. Then select “Connect”.";
    case "medtronic":
      return "Follow the steps on the screen to sign in to CareLink.";
    default:
      return "The user name and the password. Then select “Connect”.";
  }
}

function setupStops(source: Source): NonNullable<Step["stops"]> {
  const nightscout = source.kind === "nightscout";
  const connector = {
    label: nightscout ? "Open the Nightscout connection" : "Open Connectors & apps",
    path: nightscout ? "/settings/connectors/nightscout" : "/settings/connectors",
  };
  return [
    {
      where: "At the account or the sign-in",
      fixes: [
        SIGN_IN_AGAIN,
        {
          problem: "I closed the page before the questions",
          fix: "Open the address of your site again. The setup starts by itself.",
        },
      ],
    },
    {
      where: "At the list of sources",
      fixes: [
        {
          problem: source.title ? `I cannot find ${source.title}` : "I do not know what to select",
          fix: source.title
            ? nightscout
              ? "Go back to “How are you arriving?” and select the answer about Nightscout data."
              : `Look for “${source.label}”. It is below “${source.kind === "app" ? "Phone apps" : "Cloud services"}”.`
            : "Select “Skip for now”. The next part of this guide helps you.",
        },
      ],
    },
    ...(source.kind === "none"
      ? []
      : [
          {
            where: source.kind === "app" ? "At the key" : "At the password",
            fixes: [
              source.kind === "app"
                ? {
                    problem: "I closed the page before I copied the key",
                    fix: `Go back to the list and select ${source.title} again. Nocturne makes a new key.`,
                  }
                : nightscout
                  ? {
                      problem: "The address or the secret is not accepted",
                      fix: "Copy the address from the browser while Nightscout is open. Then type the API secret again.",
                    }
                  : WRONG_PASSWORD,
            ],
          },
        ]),
    {
      where: "I skipped a question, or I left the setup",
      fixes: [
        {
          problem: "The setup opens again",
          fix: "Continue there. If it starts at the first question, give the same answers.",
        },
        {
          problem: "My site is open, and the setup is gone",
          fix: "The setup does not open again. You can still connect the source here.",
          action:
            nightscout || source.kind === "none"
              ? connector
              : { label: "Open Connect data", path: "/setup/connect-data" },
        },
        ...(nightscout
          ? [
              {
                problem: "I skipped the import",
                fix: "You can start it on the page Move from Nightscout.",
                action: { label: "Open Move from Nightscout", path: "/settings/migration" },
              },
            ]
          : []),
      ],
    },
    {
      where: "At the end, but there is no reading",
      fixes: [
        {
          problem: "The dashboard is empty",
          fix: "That is usual for the first 10 minutes. Continue here. The next part waits for the reading.",
        },
      ],
    },
  ];
}

/** The only moment that the guide celebrates: someone looked at a reading in Nocturne. */
function firstReadingChapter(input: PlanInput, source: Source): Chapter {
  const nightscout = source.kind === "nightscout";
  const node = nightscout ? "nightscout" : source.kind === "app" ? "aid" : "glucose";
  const look = lookStep(source.id);
  const steps: Record<Source["kind"], Step[]> = {
    cloud: [look],
    app: [look],
    nightscout: [
      {
        ...look,
        body: [
          "Open Nocturne and Nightscout. Look at the glucose number and at the time below it.",
          ...look.body,
        ],
        sees: "The same number on both sites, or numbers that are a few minutes apart.",
      },
    ],
    none:
      source.id === "meter"
        ? meterSteps()
        : [...pickSteps("unknown", undefined, "/setup/connect-data", "Open Connect data"), look],
  };
  return {
    id: "glucose",
    title:
      source.kind === "none" && source.id !== "meter"
        ? "Connect your sensor"
        : "See the first reading",
    result:
      source.id === "meter"
        ? "Your first value shows in Nocturne."
        : nightscout
          ? "Glucose from Nightscout shows in Nocturne."
          : "Glucose shows in Nocturne.",
    note: nightscout ? "Older data can still be on its way." : undefined,
    needs: source.id === "meter" ? ["The last value from your meter"] : ["Some minutes of time"],
    minutes: [5, 15],
    glucose: true,
    connects: ["nocturne", node],
    steps: steps[source.kind],
  };
}

function lookStep(source: string): Step {
  return {
    id: `glucose-look:${source}`,
    title: "Look for the first reading",
    body: ["The first one can need 10 minutes. You can close this page and look again later."],
    device: "here",
    picture: { kind: "reading" },
    action: { label: "Open my Nocturne", path: "/" },
    sees: "A glucose number in Nocturne, with the time of the reading.",
    fixes: [
      NO_READING_YET,
      {
        problem: "There is still no number after 30 minutes",
        fix: "Make sure that the app of the sensor shows a number now. Then look at the connection in Nocturne.",
        action: { label: "Open Connectors & apps", path: "/settings/connectors" },
      },
      {
        problem: "Nocturne opens its setup again",
        fix: "Go through it to the end. At “You are in.”, select “Continue setting up”.",
      },
    ],
    community: "nocturne",
  };
}

/** SAMPLE: the install script guide, cut into single steps. #7967 shares them with the guide. */
function serverReadySteps(input: PlanInput): Step[] {
  // @wc-ignore
  const host = docsSite.host ?? "<your domain>";
  const other = selected(input, "server").find((option) => option.id !== "linux");
  // @wc-ignore
  const records = `${host}      A   <the IP address of your server>\n*.${host}    A   <the IP address of your server>`;
  return [
    ...(other
      ? [
          {
            id: `server-prepare:${other.id}`,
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
          } satisfies Step,
        ]
      : []),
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
        {
          problem: "I do not have a domain",
          fix: "DuckDNS gives you one at no cost. You can also ask a person who helps you with the server.",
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
      commandHasDomain: true,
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
  ];
}

function serverSteps(input: PlanInput): Step[] {
  // @wc-ignore
  const host = docsSite.host ?? "<your domain>";
  const id = selected(input, "server")[0]?.id ?? "linux";
  // @wc-ignore
  const download =
    "curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/install.sh -o install.sh";
  // @wc-ignore
  const run = `sudo BASE_DOMAIN=${host} bash install.sh`;
  const again = {
    problem: "The installer stops with an error",
    fix: "Run the same command again. It continues where it stopped, and it keeps your keys.",
  };
  return [
    {
      id: `server-download:${id}`,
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
      id: `server-run:${id}`,
      title: "Run the installer",
      body: [
        "It installs all the parts that Nocturne needs. It can wait 10 minutes for the domain.",
        "Stay here until it finishes. In the next step, you create your account at once.",
      ],
      device: "server",
      command: run,
      commandHasDomain: true,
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
      id: `server-claim:${id}`,
      title: "Open your site now and create your account",
      body: [
        "Do this step before you take a break. The first person who opens a new site can create the owner account.",
        ...ownDevice(input),
        "Nocturne first wants a name for the site. Then it makes your account.",
      ],
      printsWarning: true,
      device: "here",
      action: { label: "Open my site", path: "/" },
      sees: "The words “Account Created”, and your recovery codes below them.",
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
      id: `server-key:${id}`,
      title: "Save the recovery codes and the instance key",
      body: [
        "The recovery codes are on the page in the browser. The instance key is in the window of the server, so keep that window open until you have it.",
        "You need them if you lose access to your site. Do not enter them in this guide.",
      ],
      device: "here",
      sees: "The codes and the key in your password manager. Then select “Continue Setup” in Nocturne.",
      fixes: [
        {
          problem: "I closed the window of the server",
          fix: "The key is also in the file /opt/nocturne/.env on your server.",
        },
      ],
      community: "nocturne",
    },
  ];
}

function nightscoutChapter(): Chapter {
  return {
    id: "side-by-side",
    title: "Copy your data from Nightscout",
    result: "Glucose from Nightscout shows in Nocturne.",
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
        picture: { kind: "reading" },
        action: { label: "Open my Nocturne", path: "/" },
        sees: "The same number on both sites, or numbers that are a few minutes apart.",
        fixes: [NO_READING_YET],
        community: "nocturne",
      },
    ],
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
    id: `glucose-app:${app}`,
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

function meterSteps(): Step[] {
  return [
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
  ];
}

/** What the Dexcom app needs before Nocturne can read the account, for a new and an existing site. */
function dexcomPhoneSteps(input: PlanInput): Step[] {
  return [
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
  ];
}

function librePhoneSteps(input: PlanInput): Step[] {
  return [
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
      id: "libre-accept",
      title: "Accept the invitation in LibreLinkUp",
      body: [
        "Sign in to the LibreLinkUp app one time. Keep its email address and password beside you.",
        "Do not enter them in this guide.",
      ],
      device: "viewer",
      sees: "A glucose number in the LibreLinkUp app.",
      fixes: [
        {
          problem: "There is no invitation",
          fix: "Go back one step. Make sure that the invitation has the same email address.",
        },
      ],
      community: "nocturne",
    },
  ];
}

function pickSteps(id: string, name: string | undefined, path: string, label: string): Step[] {
  const action = { label, path };
  return [
    {
      id: `source-pick:${id}`,
      title: name ? `Select ${name} in Nocturne` : "Select your sensor in Nocturne",
      body: ["Nocturne shows a list with pictures. Select the one that you know."],
      device: "here",
      picture: { kind: "screenshot", id: "connect-data-source" },
      action,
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
      id: `source-sign-in:${id}`,
      title: "Sign in to the account of the sensor",
      body: [
        "Use the account that the app of the sensor uses. Type the password only into Nocturne, not into this guide.",
      ],
      device: "here",
      action,
      sees: "A message that Nocturne saved the user name and password.",
      fixes: [WRONG_PASSWORD],
      community: "nocturne",
    },
  ];
}

function sensorChapter(input: PlanInput): Chapter {
  const needs = (company: string) => [`Your ${company} user name and password`];
  if (input.has("glucose", "dexcom")) {
    return {
      id: "glucose",
      title: "Connect Dexcom",
      result: "Glucose shows in Nocturne.",
      needs: [phoneForSensor("the Dexcom app", input), "The Dexcom user name and password"],
      minutes: [5, 10],
      glucose: true,
      connects: ["glucose"],
      steps: [
        ...dexcomPhoneSteps(input),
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
        lookStep("dexcom"),
      ],
    };
  }
  if (input.has("glucose", "libre")) {
    return {
      id: "glucose",
      title: "Connect FreeStyle Libre",
      result: "Glucose shows in Nocturne.",
      needs: [phoneForSensor("the Libre app", input), "A LibreLinkUp account"],
      minutes: [10, 15],
      glucose: true,
      connects: ["glucose"],
      steps: [
        ...librePhoneSteps(input),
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
        lookStep("libre"),
      ],
    };
  }
  if (input.has("glucose", "meter")) {
    return {
      id: "glucose",
      title: "Enter your first value",
      result: "Your first value shows in Nocturne.",
      needs: ["The last value from your meter"],
      minutes: [2, 5],
      glucose: true,
      connects: ["glucose"],
      steps: meterSteps(),
    };
  }
  const [sensor] = selected(input, "glucose");
  const name = sensor?.title;
  const id = sensor?.id ?? "unknown";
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
      ...pickSteps(id, name, connectors.path, connectors.label),
      enableStep(`source-enable:${id}`, connectors),
      lookStep(id),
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
        id: `pump-sign-in:${pump.id}`,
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
        id: `pump-look:${pump.id}`,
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
  return {
    id: "aid",
    title: moves ? `Move ${name} to Nocturne` : `Connect ${name}`,
    result: moves ? `${name} sends its data to Nocturne now.` : "Glucose shows in Nocturne.",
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
      ...(moves ? [lastViewers(id, name)] : []),
      {
        id: `aid-token:${id}`,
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
      ...aidPhoneSteps(id, name, moves, {
        address: docsSite.host ?? "The address of your Nocturne site",
        secret: "The token from Nocturne",
      }),
      {
        id: `aid-check:${id}`,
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
      ...(moves ? [] : [lookStep(id)]),
    ],
  };
}

/** The steps in the app itself. They change only where it sends a copy of its data. */
function aidPhoneSteps(
  id: AidId,
  name: string,
  moves: boolean,
  values: { address: string; secret: string }
): Step[] {
  const path: Record<AidId, string[]> = {
    loop: ["Settings", "Services", "Nightscout"],
    trio: ["Settings", "Services", "Nightscout"],
    aaps: ["Config builder", "Synchronization", "NSClientV3"],
  };
  return [
    {
      id: `aid-open:${id}`,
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
      id: `aid-enter:${id}`,
      title: "Enter the address and the secret",
      body: [
        moves
          ? "Replace the Nightscout address with your Nocturne address. Replace the secret with the token."
          : "Enter your Nocturne address. For the secret, enter the key or the token from Nocturne. Then save.",
      ],
      device: "wearer",
      picture: {
        kind: "path",
        app: name,
        path: [path[id][2]],
        fields: [
          { label: "Address", value: values.address },
          { label: "Secret or token", value: values.secret },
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
  ];
}

/** Someone who still looks at Nightscout sees an old number after a sender moves. */
function lastViewers(id: AidId, name: string): Step {
  return {
    id: `aid-viewers:${id}`,
    title: "Does anyone still look at Nightscout?",
    body: [
      `After this part, Nightscout gets no new data from ${name}. A person who still looks at it sees an old number.`,
      "Think of family, school, a care team, and old phones or tablets.",
    ],
    device: "here",
    sees: "",
    viewers: { app: name },
    printsWarning: true,
    fixes: [],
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
                    { label: "URL", value: docsSite.host ?? "The address of your Nocturne site" },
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
                    {
                      label: "Address",
                      value: docsSite.host ?? "The address of your Nocturne site",
                    },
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
                picture: { kind: "reading" },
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

/** SAMPLE: /setup/alerts. The page decides everything; the guide opens it and ticks it. */
function alertsChapter(input: PlanInput): Chapter {
  const helper = input.has("who", "helper");
  return {
    id: "alerts",
    title: "Choose your alerts",
    result: helper ? "The new owner can choose the alerts." : "A test alert arrived.",
    needs: helper
      ? ["Nothing. The new owner chooses where the alerts go."]
      : ["An app or an email address that can reach you when Nocturne is closed"],
    minutes: helper ? [1, 2] : [5, 10],
    connects: [],
    steps: [
      {
        id: "alerts",
        title: helper ? "Leave the alerts to the new owner" : "Choose when Nocturne alerts you",
        body: helper
          ? [
              "Alerts go to the person who owns the site, so you do not set them now.",
              "Keep the alarms of the sensor and the pump on. Nocturne does not replace them.",
            ]
          : [
              "Nocturne can send an alert to an app, for example Telegram, or to your email.",
              "Below “Where alerts go”, select “Send somewhere else”. An alert in the browser shows only while Nocturne is open.",
              "At the end, select “Send a test alert”. When it arrives, tell Nocturne on the same page.",
              "Keep the alarms of the sensor and the pump on. Nocturne does not replace them.",
            ],
        device: "here",
        action: helper ? undefined : { label: "Open Alerts", path: "/setup/alerts" },
        sees: helper
          ? "Nothing changes on this screen. The new owner gets this question in Nocturne."
          : "The words “The test alert arrived. Alerts are set up.”",
        fixes: [
          {
            problem: "The test alert did not arrive",
            fix: "Make sure that the app or the email address is correct. Then send the test alert again.",
          },
          {
            problem: "I do not want alerts from Nocturne",
            fix: "That is fine. On the page Alerts, select “Not for me”. Here, select “Leave this part for later”.",
          },
          SIGN_IN_AGAIN,
        ],
        community: "nocturne",
      },
    ],
  };
}

function peopleChapter(input: PlanInput): Chapter | undefined {
  const action = { label: "Open Sharing", path: "/setup/sharing" };
  const expired: Fix = {
    problem: "The link does not work for them",
    fix: "Each link stops after some time. Create a new one and send it again.",
  };
  if (input.has("who", "helper")) {
    return {
      id: "people",
      title: "Hand the site over",
      result: "The site has a new owner.",
      needs: ["A way to send one person a link"],
      minutes: [2, 5],
      connects: ["people"],
      steps: [
        {
          id: "people-handover",
          title: "Create a link for the new owner",
          body: [
            "When they accept the link, Nocturne is theirs. They can then invite other people.",
            "The new owner can do everything that you can do, and can also remove you.",
          ],
          device: "here",
          action,
          sees: "The words “Waiting for them to accept.”",
          fixes: [expired, SIGN_IN_AGAIN],
          community: "nocturne",
        },
      ],
    };
  }
  const people = selected(input, "people").filter((option) => option.id !== "nobody");
  if (people.length === 0) return undefined;
  const family = input.has("people", "family");
  const others = people.some((option) => option.id !== "family");
  return {
    id: "people",
    title: "Invite the other people",
    result: "Each person has their own way in.",
    needs: ["A way to send each person a link"],
    minutes: [2, 5],
    connects: ["people"],
    steps: [
      {
        id: "people-invite",
        title: "Create a link for each person",
        body: [
          ...(family ? ["For family or friends, select “Family or carers”."] : []),
          ...(others
            ? ["For a school or a care team, select “A school, clinic or someone temporary”."]
            : []),
          "Send each link only to that person, not to a group.",
        ],
        device: "here",
        picture: family ? { kind: "screenshot", id: "sharing-invite-card" } : undefined,
        action,
        sees: "A link that you can copy and send.",
        fixes: [expired, SIGN_IN_AGAIN],
        community: "nocturne",
      },
    ],
  };
}

/** Nocturne's own setup starts the import; a site from before it did not. */
function nightscoutOffChapter(imported: boolean, warning: string | undefined): Chapter {
  return {
    id: "ns-off",
    title: "Turn Nightscout off",
    result: "You use only Nocturne.",
    needs: ["The address of Nightscout and its API secret", "Access to the place where it runs"],
    minutes: [15, 30],
    optional: true,
    warning,
    connects: [],
    steps: [
      {
        id: imported ? "ns-history-check" : "ns-history",
        title: imported ? "Check that the import finished" : "Import your older data",
        body: [
          imported
            ? "The setup of your site started it. Open the History tab."
            : "The import only reads from Nightscout. It runs on the server, so you can close the page.",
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

  if (runner && sensor && sensor.id !== "meter") {
    covered.push({
      title: sensor.title,
      logo: sensor.logo,
      reason: `${runner.title} sends these readings. You do not need to connect ${sensor.title}.`,
    });
  } else if (!runner && nightscout && sensor && sensor.id !== "meter") {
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

  const existing = input.has("start", "nocturne");
  const source = sourceOf(input);
  // Nocturne's setup connects one source, one time. After that, a different one goes through the
  // settings, as it does for a person who already had a site.
  const [made] = madeWith(input);
  const inSetup = !existing && (made === undefined || madeWith(input).includes(source.id));
  const first = existing
    ? [existingSiteChapter()]
    : inSetup
      ? [
          readyChapter(input, source),
          siteChapter(input, source),
          firstReadingChapter(input, source),
        ]
      : [madeSiteChapter(input, made)];

  const byHand = nightscout && sensor?.id === "meter";
  const aidPart = (aid && runner ? [aidChapter(aid, runner.title, input)] : []).filter(
    () => nightscout || !inSetup
  );
  const sensorPart = aid || byHand || (inSetup && !nightscout) ? [] : [sensorChapter(input)];
  const pumpPart = aid ? [] : [pumpChapter(input)];
  const people = peopleChapter(input);
  const followers = [...displayChapters(input), ...(people ? [people] : [])];
  const alerts = alertsChapter(input);

  const chapters = nightscout
    ? // Followers move before senders, and Nightscout stays on until the end.
      [
        ...first,
        ...(inSetup ? [] : [nightscoutChapter()]),
        alerts,
        ...followers,
        ...aidPart,
        ...[...sensorPart, ...pumpPart].map((chapter) => chapter && later(chapter)),
        nightscoutOffChapter(inSetup, offWarning(input, runner)),
      ]
    : [...first, ...aidPart, ...sensorPart, alerts, ...pumpPart, ...followers];

  return { chapters: chapters.filter((chapter) => chapter !== undefined), covered, notYet };
}

/** Glucose already shows through Nightscout, so this connection does not bring the first one. */
function later(chapter: Chapter): Chapter {
  return chapter.glucose
    ? { ...chapter, id: "sensor", glucose: false, result: "Nocturne reads the sensor directly." }
    : chapter;
}

/** The part of a site that started with a source which the person changed later. */
function madeSiteChapter(input: PlanInput, made: string): Chapter {
  const [setup] = setupSteps(input, { kind: "none", id: made, title: "", label: "" });
  return {
    id: "site",
    title: "Create your site",
    result: "Your site is ready.",
    needs: [],
    minutes: [10, 20],
    connects: ["nocturne"],
    steps: input.has("hosting", "self-host") ? [setup] : [setup, addressStep("managed")],
  };
}

/** What still sends to Nightscout, or possibly does. */
function offWarning(input: PlanInput, runner: Option | undefined): string | undefined {
  if (runner && AID_IDS.some((id) => id === runner.id)) {
    return input.done.includes(`aid-check:${runner.id}`)
      ? undefined
      : `${runner.title} still sends its data to Nightscout. Move it before you turn Nightscout off.`;
  }
  const unknown = input.has("insulin", "pump") ? "runner" : "insulin";
  return input.answered(unknown)
    ? undefined
    : "If an app such as Loop runs the pump, answer that question before you turn Nightscout off.";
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
