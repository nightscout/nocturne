import Backpack from "@lucide/svelte/icons/backpack";
import BedDouble from "@lucide/svelte/icons/bed-double";
import CircleSlash from "@lucide/svelte/icons/circle-slash";
import Cloud from "@lucide/svelte/icons/cloud";
import Droplet from "@lucide/svelte/icons/droplet";
import HandHelping from "@lucide/svelte/icons/hand-helping";
import HeartHandshake from "@lucide/svelte/icons/heart-handshake";
import Laptop from "@lucide/svelte/icons/laptop";
import Pen from "@lucide/svelte/icons/pen";
import RadioReceiver from "@lucide/svelte/icons/radio-receiver";
import Server from "@lucide/svelte/icons/server";
import Smartphone from "@lucide/svelte/icons/smartphone";
import Sprout from "@lucide/svelte/icons/sprout";
import Stethoscope from "@lucide/svelte/icons/stethoscope";
import Syringe from "@lucide/svelte/icons/syringe";
import TabletSmartphone from "@lucide/svelte/icons/tablet-smartphone";
import User from "@lucide/svelte/icons/user";
import Users from "@lucide/svelte/icons/users";
import type { Option, Question, QuestionId } from "./types.js";

/** What the wording and the options of a question depend on. */
export interface Asker {
  self: boolean;
  /** The name to print, or empty. */
  name: string;
  has(question: QuestionId, option: string): boolean;
}

/** One sentence for each reader, so a translator gets whole sentences. */
export function voice(asker: Asker, self: string, named: string, other: string): string {
  if (asker.self) return self;
  return asker.name ? named : other;
}

/** SAMPLE products. The real list comes from #7963. */
function sensors(): Option[] {
  return [
    {
      id: "dexcom",
      title: "Dexcom",
      description: "G6, G7 or ONE+",
      logo: "dexcom.png",
      search: "g6 g7 one share clarity cgm",
    },
    {
      id: "libre",
      title: "FreeStyle Libre",
      description: "Libre 2 or Libre 3",
      logo: "libre.png",
      search: "abbott librelink librelinkup fsl cgm",
    },
    {
      id: "medtronic",
      title: "Medtronic sensor",
      description: "Guardian or Simplera",
      logo: "medtronic.jpg",
      search: "carelink minimed guardian simplera cgm",
    },
    {
      id: "eversense",
      title: "Eversense",
      logo: "eversense.png",
      search: "senseonics implant cgm",
    },
    {
      id: "meter",
      title: "A meter with test strips",
      icon: Droplet,
      search: "finger prick bg blood glucose contour accu-chek",
    },
  ];
}

function pumps(): Option[] {
  return [
    { id: "omnipod-5", title: "Omnipod 5", logo: "omnipod.png", search: "insulet pod op5" },
    { id: "omnipod-dash", title: "Omnipod DASH", logo: "omnipod.png", search: "insulet pod" },
    {
      id: "tandem",
      title: "Tandem",
      description: "t:slim X2 or Mobi",
      logo: "tandem.png",
      search: "tslim mobi control-iq source",
    },
    {
      id: "minimed",
      title: "MiniMed 780G",
      logo: "medtronic.jpg",
      search: "medtronic carelink 770g smartguard",
    },
    {
      id: "ypsopump",
      title: "YpsoPump",
      logo: "mylife.png",
      search: "mylife camaps ypsomed glooko",
    },
    { id: "twiist", title: "twiist", logo: "twiist.png", search: "sequel tidepool" },
    {
      id: "medtrum",
      title: "Medtrum Nano",
      description: "Not yet in Nocturne",
      logo: "medtrum.jpg",
      search: "touchcare",
    },
  ];
}

function runners(asker: Asker): Option[] {
  const iphone = !asker.has("phone", "android");
  const android = !asker.has("phone", "iphone");
  return [
    {
      id: "itself",
      title: "The pump itself",
      description: "Its own automation, or the settings that you enter",
      icon: Syringe,
      search: "smartadjust control-iq smartguard camaps manual omnipod automated",
    },
    ...(iphone
      ? [
          {
            id: "loop",
            title: "Loop",
            description: "An iPhone app that you build",
            logo: "loop.png",
            search: "loopkit ios diy",
          },
          {
            id: "trio",
            title: "Trio",
            description: "An iPhone app that you build",
            logo: "trio.jpg",
            search: "iaps openaps ios diy",
          },
        ]
      : []),
    ...(android
      ? [
          {
            id: "aaps",
            title: "AAPS",
            description: "An Android app that you build",
            logo: "aaps.png",
            search: "androidaps openaps diy",
          },
        ]
      : []),
  ];
}

function displays(asker: Asker): Option[] {
  const phone = "On a phone";
  const bed = "Beside the bed";
  return [
    ...(asker.has("places", "phone")
      ? [
          {
            id: "browser",
            group: phone,
            title: "Nocturne in the browser",
            description: "No app to install",
            logo: "nocturne.png",
            search: "web safari chrome",
          },
          {
            id: "loopfollow",
            group: phone,
            title: "LoopFollow",
            description: "An iPhone app for followers",
            icon: Smartphone,
            search: "loop follow",
          },
        ]
      : []),
    ...(asker.has("places", "bed")
      ? [
          {
            id: "clock",
            group: bed,
            title: "A spare phone or tablet",
            description: "It shows the Nocturne Clock",
            icon: TabletSmartphone,
            search: "nocturne clock old ipad",
          },
          {
            id: "sugarpixel",
            group: bed,
            title: "Sugarpixel",
            description: "A glucose clock that you buy",
            icon: RadioReceiver,
            search: "sugar pixel customtypeone",
          },
        ]
      : []),
  ];
}

export function question(id: QuestionId, asker: Asker): Question {
  switch (id) {
    case "who":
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
            search: "son daughter child parent partner",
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
          "Think of the person who wears the sensor.",
          "If that is you, select Me. Without an answer, the guide speaks to you as that person.",
        ],
      };
    case "start":
      return {
        id,
        topic: "start",
        title: "Do you use Nocturne or Nightscout now?",
        options: [
          {
            id: "new",
            title: "No, I am new to both",
            description: "Most people start here.",
            icon: Sprout,
          },
          {
            id: "nightscout",
            title: "I use Nightscout",
            description: "It stays on while you try Nocturne.",
            logo: "nightscout.png",
            search: "ns cgm in the cloud heroku",
          },
          {
            id: "nocturne",
            title: "I have a Nocturne site",
            description: "You want to connect more devices.",
            logo: "nocturne.png",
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
          "Look at the app that shows the glucose number. The name of the sensor is usually on its first screen.",
          "Without an answer, the plan has a step to find it in Nocturne.",
        ],
      };
    case "phone":
      return {
        id,
        topic: "glucose",
        title: "Which phone shows the readings?",
        options: [
          { id: "iphone", title: "An iPhone", icon: Smartphone, search: "apple ios" },
          {
            id: "android",
            title: "An Android phone",
            icon: Smartphone,
            search: "samsung pixel google",
          },
          {
            id: "none",
            title: "No phone",
            description: "A receiver or a reader shows them.",
            icon: RadioReceiver,
          },
        ],
        help: [
          "If the back of the phone has an apple on it, it is an iPhone. Other phones are usually Android.",
          "Without an answer, the steps say only “the phone”.",
        ],
      };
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
          "The name is on the front of the pump, or on the first screen of its app.",
          "Without an answer, the plan sets up glucose only. You can add the pump later.",
        ],
      };
    case "runner":
      return {
        id,
        topic: "insulin",
        title: "What runs the pump?",
        lead: "This tells the guide which app already has the pump data.",
        options: runners(asker),
        help: [
          "If nobody built a special app for the pump, select The pump itself.",
          "Without an answer, the plan uses the cloud account of the pump maker.",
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
          { id: "phone", title: "On a phone", icon: Smartphone, search: "loopfollow mobile" },
          {
            id: "bed",
            title: "Beside the bed",
            icon: BedDouble,
            search: "night clock sugarpixel alarm bedroom",
          },
          { id: "computer", title: "On a computer", icon: Laptop, search: "browser desktop work" },
        ],
        help: [
          "Start with one place. A phone is a good first one.",
          "Without an answer, you see glucose on your Nocturne site. You can add places later.",
        ],
      };
    case "displays":
      return {
        id,
        topic: "places",
        title: "What do you want to use there?",
        lead: "Select the things that you have, or that you want to try.",
        several: true,
        options: displays(asker),
        help: [
          "You do not need to buy anything. A phone or a tablet that you already have is sufficient.",
          "Without an answer, the plan uses the browser and the Nocturne Clock.",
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
            icon: Stethoscope,
            search: "doctor clinic endocrinologist nurse",
          },
          { id: "nobody", title: "Nobody else", icon: User, alone: true },
        ],
        help: [
          "You can invite people on any day after the setup.",
          "Without an answer, only you can see the data.",
        ],
      };
    case "hosting":
      return {
        id,
        topic: "hosting",
        title: "Where will your Nocturne run?",
        lead: "Nocturne is a website of your own. It needs a computer that is always on.",
        options: [
          {
            id: "managed",
            title: "A provider runs it",
            description:
              "You sign up, and the provider stores the data. For example, nocturne.run starts at US$5 a month.",
            icon: Cloud,
            search: "managed hosted cloud nocturne.run",
          },
          {
            id: "self-host",
            title: "I run it on my own server",
            description: "You install it and keep it up to date.",
            icon: Server,
            search: "self-host docker raspberry pi vps linux",
          },
        ],
        help: [
          "If you do not know what a server is, a provider is the shorter way.",
          "Without an answer, the plan uses a provider. You see the price before you sign up, and you can move to your own server later.",
        ],
      };
    case "server":
      return {
        id,
        topic: "hosting",
        title: "Which server do you have?",
        lead: "The guide selects an installation guide from your answer.",
        options: [
          {
            id: "linux",
            title: "A Linux server",
            description: "A VPS, a home server or a Raspberry Pi",
            icon: Server,
            search: "ubuntu debian vps raspberry pi",
          },
          {
            id: "oracle",
            title: "No server yet",
            description: "Make a free one at Oracle Cloud",
            logo: "oracle.svg",
          },
          { id: "proxmox", title: "Proxmox VE", logo: "proxmox.svg" },
          { id: "portainer", title: "Portainer", logo: "portainer.jpg", search: "docker" },
          { id: "home-assistant", title: "Home Assistant", logo: "home-assistant.png" },
        ],
        help: [
          "If you rented a server or use a Raspberry Pi, select A Linux server.",
          "Without an answer, the plan uses the install script for Linux.",
        ],
      };
  }
}
