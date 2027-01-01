/**
 * The picture on each page's social card, in the order `pictureFor` looks: this table, then the
 * first screenshot the page itself embeds, then the picture of its section's first page.
 *
 * @typedef {[x: number, y: number, width: number, height: number]} Crop In pixels of the source.
 *
 * @typedef {{ shot: string; crop?: Crop }} Shot An id of the @nocturne/screenshots manifest.
 *
 * @typedef {{ film: string; at: number; crop: Crop }} Film A moment, in seconds, of a docs video.
 *
 * @typedef {{ file: string; of: string; crop?: Crop }} File An image, from `src/Web/packages`.
 *
 * @typedef {{ logos: string[]; of: string }} Logos Files of the app's `static/logos`, beside
 *   Nocturne's own.
 *
 * @typedef {{ code: string; of: string }} Code Commands or settings the page gives.
 *
 * @typedef {Shot | Film | File | Logos | Code} Picture
 */

/** The app's main column, without its sidebar, in a screenshot of a whole page. */
export const MAIN_COLUMN = [512, 0, 2368, 1800];

/** The same, for the pages that center their content and so begin with a margin. */
const CENTERED = /** @type {Crop} */ ([690, 0, 2190, 1800]);

/**
 * Where a screenshot reads best at the size of a card, unless a picture gives its own crop.
 *
 * @type {Record<string, Crop>}
 */
export const SHOT_CROPS = {
  "alerts-configuration": CENTERED,
  "alerts-history": CENTERED,
  "alerts-simulator": CENTERED,
  "clock-list": CENTERED,
  "connect-data-source": CENTERED,
  "connections-list": CENTERED,
  "deduplication-card": [0, 40, 1000, 252],
  "food-composer": [0, 0, 1100, 778],
  "settings-overview": CENTERED,
  "sharing-guest-links": [0, 0, 1060, 436],
  "sharing-settings": CENTERED,
};

/** Where the report films show the page: the rest of the frame is the caption. */
const REPORT = /** @type {Crop} */ ([244, 120, 1190, 730]);

/** @type {File} */
const WIDGET = {
  file: "../../Widgets/Nocturne.Widget.Windows11/Images/WidgetScreenshotLarge.png",
  of: "the Nocturne logo of the Windows widget",
};

/** @type {File} */
const PEBBLE = {
  file: "../../Pebble/store/images/emery_in-range.png",
  of: "the Nocturne watchface for Pebble",
};

/** @type {File} */
const TV = {
  file: "portal/src/lib/assets/samsung-tv/home.webp",
  crop: [700, 0, 1220, 1080],
  of: "the Nocturne app on a Samsung TV",
};

/** @type {Record<string, Picture>} */
export const PICTURES = {
  "/": { shot: "dashboard-overview", crop: [545, 265, 2335, 1535] },
  "/features": { shot: "alerts-simulator" },
  "/demo": { shot: "dashboard-overview", crop: [560, 760, 2300, 1040] },
  "/faq": { shot: "connect-data-source" },
  "/roadmap": { shot: "custom-report-workspace" },
  "/changelog": {
    code: "docker compose pull\ndocker compose up -d",
    of: "the commands that update Nocturne",
  },
  "/blog": { shot: "report-readings" },
  "/get-involved": {
    code: "git clone https://github.com/\n  nightscout/nocturne\ncd nocturne\nscripts/setup.sh\naspire start",
    of: "the commands that start Nocturne from its source",
  },
  "/scalar": {
    code: "GET /api/v4/glucose/sensor\n\nGET /api/v3/entries\nGET /api/v2/properties\nGET /api/v1/entries.json",
    of: "endpoints of the Nocturne and Nightscout APIs",
  },

  "/docs": { shot: "dashboard-overview" },
  "/docs/getting-started": { shot: "connect-data-source" },
  "/docs/migrating-from-nightscout": {
    logos: ["nightscout.png"],
    of: "the logos of Nightscout and Nocturne",
  },
  "/docs/managed-service": {
    logos: ["nocturne-run.svg"],
    of: "the logos of nocturne.run and Nocturne",
  },

  "/docs/installation": {
    logos: ["docker-compose.png", "podman.svg", "proxmox.svg", "home-assistant.png"],
    of: "the logos of Docker Compose, Podman, Proxmox and Home Assistant",
  },
  "/docs/installation/install-script": {
    code: "sudo BASE_DOMAIN=nocturne.example.com\n  bash install.sh",
    of: "the command that installs Nocturne",
  },
  "/docs/installation/docker-compose": {
    logos: ["docker-compose.png"],
    of: "the logos of Docker Compose and Nocturne",
  },
  "/docs/installation/podman": {
    logos: ["podman.svg"],
    of: "the logos of Podman and Nocturne",
  },
  "/docs/installation/portainer": {
    logos: ["portainer.jpg"],
    of: "the logos of Portainer and Nocturne",
  },
  "/docs/installation/oracle-cloud": {
    logos: ["oracle.svg"],
    of: "the logos of Oracle and Nocturne",
  },
  "/docs/installation/proxmox": {
    logos: ["proxmox.svg"],
    of: "the logos of Proxmox and Nocturne",
  },
  "/docs/installation/home-assistant": {
    logos: ["home-assistant.png"],
    of: "the logos of Home Assistant and Nocturne",
  },
  "/docs/installation/kubernetes": {
    logos: ["kubernetes.svg"],
    of: "the logos of Kubernetes and Nocturne",
  },
  "/docs/installation/byo-postgres": {
    logos: ["postgresql.svg"],
    of: "the logos of PostgreSQL and Nocturne",
  },
  "/docs/installation/reverse-proxy": {
    logos: ["nginx.svg"],
    of: "the logos of nginx and Nocturne",
  },
  "/docs/installation/lost-env-file": {
    code: "# .env\nBASE_DOMAIN=nocturne.example.com\nINSTANCE_KEY=\nPOSTGRES_PASSWORD=",
    of: "an .env file with no keys",
  },
  "/docs/installation/move-server": {
    code: "docker compose stop\n\n# copy the database\n# to the new server\n\ndocker compose up -d",
    of: "the commands that stop and start Nocturne",
  },

  "/docs/authentication": { shot: "sign-in" },
  "/docs/authentication/google": {
    logos: ["google.webp"],
    of: "the logos of Google and Nocturne",
  },
  "/docs/authentication/github": {
    logos: ["github.png"],
    of: "the logos of GitHub and Nocturne",
  },
  "/docs/authentication/apple": {
    logos: ["apple.svg"],
    of: "the logos of Apple and Nocturne",
  },
  "/docs/authentication/oidc": {
    code: "https://id.example.com\n  /.well-known\n  /openid-configuration",
    of: "the address of an OpenID Connect discovery document",
  },

  "/docs/food": { shot: "food-catalog" },

  "/docs/reports": { film: "overview", at: 14, crop: REPORT },
  "/docs/reports/executive-summary": {
    film: "executive-summary",
    at: 14,
    crop: [30, 250, 1190, 610],
  },
  "/docs/reports/agp": { film: "agp", at: 14, crop: REPORT },
  "/docs/reports/glucose-distribution": {
    film: "glucose-distribution",
    at: 30,
    crop: [400, 20, 1120, 800],
  },
  "/docs/reports/hourly-stats": { film: "hourly-stats", at: 30, crop: REPORT },
  "/docs/reports/day-in-review": { film: "day-in-review", at: 14, crop: [60, 20, 1300, 780] },
  "/docs/reports/comparison": { film: "comparison", at: 30, crop: REPORT },
  "/docs/reports/trends": { film: "overview", at: 14, crop: [255, 175, 560, 560] },
  "/docs/reports/ehba1c": { film: "ehba1c", at: 14, crop: REPORT },
  "/docs/reports/insulin-delivery": { film: "insulin-delivery", at: 14, crop: REPORT },
  "/docs/reports/basal-analysis": { film: "basal-analysis", at: 14, crop: REPORT },
  "/docs/reports/idp": { film: "idp", at: 14, crop: [300, 20, 1330, 810] },
  "/docs/reports/data-quality": { film: "data-quality", at: 14, crop: [130, 230, 1190, 620] },
  "/docs/reports/battery": { film: "battery", at: 14, crop: [600, 20, 1190, 810] },
  "/docs/reports/heart-rate": { film: "heart-rate", at: 30, crop: REPORT },

  "/docs/reports/loop-analysis": { shot: "loop-analysis-net-correction" },
  "/docs/reports/loop-analysis/daily-profile": { shot: "loop-analysis-daily-glucose" },
  "/docs/trackers/everyday-use": { shot: "tracker-complete-dialog" },
  "/docs/alerts/conditions": { shot: "alert-rule-add-picker" },
  "/docs/alerts/recipes": { shot: "alert-rule-editor" },
  "/docs/alerts/when-an-alert-fires": { shot: "alerts-history" },

  "/docs/bots": {
    logos: ["discord.png", "slack.png", "telegram.png", "whatsapp.png"],
    of: "the logos of Discord, Slack, Telegram and WhatsApp",
  },
  "/docs/bots/discord": { logos: ["discord.png"], of: "the logos of Discord and Nocturne" },
  "/docs/bots/slack": { logos: ["slack.png"], of: "the logos of Slack and Nocturne" },
  "/docs/bots/telegram": { logos: ["telegram.png"], of: "the logos of Telegram and Nocturne" },
  "/docs/bots/whatsapp": { logos: ["whatsapp.png"], of: "the logos of WhatsApp and Nocturne" },

  "/docs/data-sources/google-health": {
    logos: ["google-health.png"],
    of: "the logos of Google Health and Nocturne",
  },
  "/docs/data-sources/oura": { logos: ["oura.png"], of: "the logos of Oura and Nocturne" },

  "/docs/configuration": { shot: "settings-overview" },
  "/docs/usage-report": {
    code: '{\n  "schema": 1,\n  "version": "0.5.0",\n  "activeTenants": 1\n}',
    of: "the part of the usage report that is always sent",
  },
  "/docs/page-counts": {
    code: '{\n  "date": "2026-11-27",\n  "routeId":\n    "/(authenticated)/reports/agp",\n  "count": 140\n}',
    of: "the count of one page on one day",
  },
  "/docs/updates": {
    code: "docker compose run --rm\n  --no-deps nocturne-api\n  migrate",
    of: "the command that updates the database",
  },
  "/docs/observability": {
    code: "OTEL_EXPORTER_OTLP_ENDPOINT=\n  http://otel-collector:4317\nOTEL_EXPORTER_OTLP_PROTOCOL=grpc",
    of: "the OpenTelemetry settings",
  },

  "/docs/browser-extension": {
    file: "browser-extension/store/images/screenshot-popup.png",
    of: "the popup of the browser extension",
    crop: [780, 50, 420, 640],
  },
  "/docs/browser-extension-privacy": {
    file: "browser-extension/store/images/screenshot-options-chrome.png",
    of: "the settings of the browser extension",
    crop: [600, 75, 600, 650],
  },

  "/docs/windows-widget": WIDGET,
  "/docs/windows-widget-privacy": WIDGET,

  "/docs/pebble": PEBBLE,
  "/docs/pebble-privacy": PEBBLE,

  "/docs/samsung-tv": TV,
  "/docs/samsung-tv-privacy": TV,

  "/docs/connecting-apps/device-flow": { shot: "device-code-entry" },
  "/docs/connecting-apps/aid-app-keys": { shot: "api-token-create" },
  "/docs/connecting-apps/n8n": { logos: ["n8n.png"], of: "the logos of n8n and Nocturne" },
  "/docs/connecting-apps/alexa": {
    code: "“bg”\n\n“142 and holding\n as of 3 minutes ago.”",
    of: "a question to Alexa and its answer",
  },

  "/docs/sdks": {
    code: "npm install @nightscoutfoundation/nocturne",
    of: "the command that installs an SDK",
  },
  "/docs/ai-skills": {
    code: "npx skills add\n  getnocturne.dev",
    of: "the command that installs the agent skills",
  },
};
