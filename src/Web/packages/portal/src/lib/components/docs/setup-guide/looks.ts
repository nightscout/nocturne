import Droplet from "@lucide/svelte/icons/droplet";
import Laptop from "@lucide/svelte/icons/laptop";
import MonitorSmartphone from "@lucide/svelte/icons/monitor-smartphone";
import RadioReceiver from "@lucide/svelte/icons/radio-receiver";
import Smartphone from "@lucide/svelte/icons/smartphone";
import TabletSmartphone from "@lucide/svelte/icons/tablet-smartphone";
import Tv from "@lucide/svelte/icons/tv";
import Users from "@lucide/svelte/icons/users";
import type { PumpId, SensorId } from "./matrix.js";
import type { ProductId, Role } from "./products.js";
import type { Look } from "./types.js";

const LOGOS: Partial<Record<ProductId | SensorId | PumpId, string>> = {
  "dexcom-g6": "dexcom",
  "dexcom-g7": "dexcom",
  "dexcom-one-plus": "dexcom",
  libre2: "libre",
  "libre2-plus": "libre",
  "libre3-plus": "libre",
  "guardian-4": "medtronic",
  "simplera-sync": "medtronic",
  "eversense-e3": "eversense",
  "eversense-365": "eversense",
  "omnipod-dash": "omnipod",
  "omnipod-eros": "omnipod",
  "omnipod-5": "omnipod",
  "medtronic-paradigm": "medtronic",
  "minimed-780g": "medtronic",
  "tslim-x2": "tandem",
  "tandem-mobi": "tandem",
  "medtrum-nano": "medtrum.jpg",
  ypsopump: "mylife",
  twiist: "twiist",
  dexcom: "dexcom",
  librelinkup: "libre",
  eversense: "eversense",
  carelink: "carelink",
  tandem: "tandem",
  glooko: "glooko",
  tidepool: "tidepool",
  gluroo: "gluroo",
  nightscout: "nightscout",
  nocturneremote: "nocturne",
  "nightscout-uploader": "nightscout",
  myfitnesspal: "myfitnesspal",
  googlehealth: "google-health",
  oura: "oura",
  homeassistant: "home-assistant",
  loop: "loop",
  trio: "trio",
  aaps: "aaps",
  iaps: "iaps",
  xdrip: "xdrip",
  xdrip4ios: "xdrip4ios",
  zukka: "zukka",
  juggluco: "juggluco",
  spike: "spike",
  glucotracker: "glucotracker",
  prelude: "prelude",
  sugarmate: "sugarmate",
  discord: "discord",
  slack: "slack",
  telegram: "telegram",
  whatsapp: "whatsapp",
  "phone-browser": "nocturne",
};

const VIEW_ICONS: Partial<Record<ProductId, Look["icon"]>> = {
  "member-account": Users,
  "guest-link": Users,
  loopfollow: Smartphone,
  nightwatch: Smartphone,
  clock: TabletSmartphone,
  "browser-extension": Laptop,
  "windows-widget": Laptop,
  "windows-tray": Laptop,
  "samsung-tv": Tv,
  sugarpixel: RadioReceiver,
};

const ROLE_ICONS: Record<Role, Look["icon"]> = {
  account: Droplet,
  app: Smartphone,
  extra: Droplet,
  view: MonitorSmartphone,
  alert: MonitorSmartphone,
};

export function lookOf(id: ProductId, role: Role): Look {
  return LOGOS[id] ? { logo: LOGOS[id] } : { icon: VIEW_ICONS[id] ?? ROLE_ICONS[role] };
}

export function deviceLook(kind: "sensor" | "pump", id: SensorId | PumpId): Look {
  return LOGOS[id] ? { logo: LOGOS[id] } : { icon: kind === "sensor" ? Droplet : RadioReceiver };
}
