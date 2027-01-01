import type { ResolvedPathname } from "$app/types";
import type { DOCS_SECTION_IDS } from "#lib/analytics.js";

export type DocsSectionId = (typeof DOCS_SECTION_IDS)[number];

export type DocsPage = {
  href: ResolvedPathname;
  /** The page's name in its `<title>`, breadcrumb and social card. */
  title: string;
  /** The search result snippet and social description: 150 to 160 characters, no treatment advice. */
  description: string;
};

export type DocsNavItem = Omit<DocsPage, "title"> & {
  label: string;
  /** Given where the label says too little without the section above it, such as "Overview". */
  title?: string;
};

export type DocsNavSection = {
  /** Stable id reported as the `section` property of a `Docs Nav` event. */
  id: DocsSectionId;
  title: string;
  items: DocsNavItem[];
};

/**
 * The docs sidebar, as data. Icons live in DocsSidebar.svelte rather than here so that this module
 * stays free of Svelte imports and can be unit-tested under plain node.
 */
export const DOCS_NAV_SECTIONS: DocsNavSection[] = [
  {
    id: "getting-started",
    title: "Getting started",
    items: [
      {
        href: "/docs",
        label: "Overview",
        title: "Documentation",
        description:
          "Guides for Nocturne, the open-source diabetes dashboard: install it, connect Dexcom, Libre, Loop or AAPS, share your data, set up alerts and read reports.",
      },
      {
        href: "/docs/getting-started",
        label: "Quick start",
        description:
          "Get Nocturne running in a few minutes. Choose a managed provider or your own server, open your site, create an account and connect your first data source.",
      },
      {
        href: "/docs/migrating-from-nightscout",
        label: "Migrating from Nightscout",
        description:
          "Move from Nightscout to Nocturne: import your Nightscout data by API or MongoDB, run both sites together, and move Loop, AAPS, Trio, xDrip+ and followers.",
      },
    ],
  },
  {
    id: "managed-service",
    title: "Managed service",
    items: [
      {
        href: "/docs/managed-service",
        label: "Providers",
        title: "Managed service providers",
        description:
          "Use Nocturne without a server of your own. See the providers that host it for you, how to sign up with one, and the site address that each provider gives you.",
      },
    ],
  },
  {
    id: "installation",
    title: "Installation",
    items: [
      {
        href: "/docs/installation",
        label: "Overview",
        title: "Installation",
        description:
          "Install Nocturne on your own server. Compare the install script, Docker Compose, Podman, Portainer, Oracle Cloud, Proxmox VE and Home Assistant guides.",
      },
      {
        href: "/docs/installation/install-script",
        label: "Install script",
        description:
          "Install Nocturne on a Linux server with one script. It installs Docker, makes the keys and passwords, gets the HTTPS certificates and starts your new site.",
      },
      {
        href: "/docs/installation/docker-compose",
        label: "Docker Compose",
        description:
          "Run Nocturne with Docker Compose. Download the bundle, set your domain, keys and passwords in the .env file, and start your self-hosted diabetes dashboard.",
      },
      {
        href: "/docs/installation/podman",
        label: "Podman",
        description:
          "Run the Nocturne Docker Compose bundle on Podman, without Docker. Prepare Podman, make your keys and passwords, and start Nocturne together with the server.",
      },
      {
        href: "/docs/installation/portainer",
        label: "Portainer",
        description:
          "Deploy Nocturne from the Portainer web interface, with no command line. Fill in the guided form for your domain, keys and passwords, then deploy the stack.",
      },
      {
        href: "/docs/installation/oracle-cloud",
        label: "Oracle Cloud",
        description:
          "Host Nocturne on the Oracle Cloud Always Free tier. One command in the browser sets up the server, the network, HTTPS and Nocturne, with no SSH or Docker.",
      },
      {
        href: "/docs/installation/proxmox",
        label: "Proxmox VE",
        description:
          "Install Nocturne on Proxmox VE with one command in the node shell. It makes an unprivileged Debian container and runs the Nocturne install script inside it.",
      },
      {
        href: "/docs/installation/home-assistant",
        label: "Home Assistant",
        description:
          "Run Nocturne as a Home Assistant app, with its database, API, web app and HTTPS server included. Home Assistant backups also keep all of your Nocturne data.",
      },
      {
        href: "/docs/installation/kubernetes",
        label: "Kubernetes",
        description:
          "Install Nocturne on a Kubernetes cluster with its Helm chart. Create the database and the Secrets, write your values file, and start your first site over HTTPS.",
      },
      {
        href: "/docs/installation/byo-postgres",
        label: "Bring your own PostgreSQL",
        description:
          "Use Nocturne with a managed PostgreSQL service or your own database server. Create the three database roles, set the connection strings and start the stack.",
      },
      {
        href: "/docs/installation/reverse-proxy",
        label: "Bring your own reverse proxy",
        description:
          "Put Nocturne behind nginx, Traefik, HAProxy or your own Caddy. End TLS at your proxy, send plain HTTP to the Nocturne gateway and set the correct headers.",
      },
      {
        href: "/docs/installation/lost-env-file",
        label: "Lost the .env file",
        description:
          "Recover a Nocturne server after you lose its .env file. Make a new instance key, data protection key and database passwords, and set them in your database.",
      },
      {
        href: "/docs/installation/move-server",
        label: "Move to another server",
        description:
          "Move a self-hosted Nocturne site to new hardware with all of its data. Stop the old server, copy the PostgreSQL data and start the same stack on the new one.",
      },
    ],
  },
  {
    id: "authentication",
    title: "Authentication",
    items: [
      {
        href: "/docs/authentication",
        label: "Overview",
        title: "Authentication",
        description:
          "How people sign in to Nocturne: passkeys in place of passwords, an optional authenticator app, recovery codes, and sign-in with Google, GitHub, Apple or OIDC.",
      },
      {
        href: "/docs/authentication/passkeys",
        label: "Passkeys & fallbacks",
        title: "Passkeys and fallbacks",
        description:
          "Sign in to Nocturne with a passkey. See how to add an authenticator app as a second step, and how recovery codes keep your account open if you lose a device.",
      },
      {
        href: "/docs/authentication/request-membership",
        label: "Request membership",
        description:
          "Let people ask to join your Nocturne site. See how a membership request works, what the owner approves or refuses, and how to turn the requests on and off.",
      },
      {
        href: "/docs/authentication/google",
        label: "Sign in with Google",
        description:
          "Add Google sign-in to your Nocturne server. Create the OAuth credentials in Google Cloud Console, set the callback URL and register the provider in Nocturne.",
      },
      {
        href: "/docs/authentication/github",
        label: "Sign in with GitHub",
        description:
          "Add GitHub sign-in to your Nocturne server. Create an OAuth App on GitHub, set the callback URL, copy the client secret and register the provider in Nocturne.",
      },
      {
        href: "/docs/authentication/apple",
        label: "Sign in with Apple",
        description:
          "Add Sign in with Apple to your Nocturne server. Make a Services ID and a private key in your Apple Developer account, and register the provider in Nocturne.",
      },
      {
        href: "/docs/authentication/oidc",
        label: "Generic OIDC",
        title: "Generic OIDC sign-in",
        description:
          "Connect Nocturne to any OpenID Connect provider, such as Okta, Auth0, Keycloak, Authentik, Microsoft Entra ID or Zitadel, with a standard discovery document.",
      },
    ],
  },
  {
    id: "sharing",
    title: "Sharing & privacy",
    items: [
      {
        href: "/docs/sharing",
        label: "Overview",
        title: "Sharing & privacy",
        description:
          "Share your glucose data from Nocturne with family, a school or a clinic. Compare public links, member accounts, guest links and clocks, and limit each one.",
      },
      {
        href: "/docs/sharing/public-link",
        label: "Public share link",
        description:
          "Make one read-only link that anyone can open with no sign-in. Choose the data that your public Nocturne link shows, limit it to 24 hours, or turn it off again.",
      },
      {
        href: "/docs/sharing/members",
        label: "Member accounts & invites",
        title: "Member accounts and invites",
        description:
          "Invite a caregiver, a clinician or a family member to your Nocturne site. Give each person an account and a role that sets the data they can see and change.",
      },
      {
        href: "/docs/sharing/guest-links",
        label: "Temporary guest links",
        description:
          "Give a clinic or a sitter a read-only view of your diabetes data without an account. A Nocturne guest link works one time and expires by itself after 48 hours.",
      },
      {
        href: "/docs/sharing/clock",
        label: "Clocks",
        description:
          "Show your glucose full screen on a bedside clock, a tablet or a spare monitor. Build a Nocturne clock face, choose what it shows and open it by its own link.",
      },
    ],
  },
  {
    id: "food",
    title: "Food & carbs",
    items: [
      {
        href: "/docs/food",
        label: "Overview",
        title: "Food & carbs",
        description:
          "How Nocturne records food: carb entries, a food catalog, meals and the foods in each meal. Learn what each record is for and where you see it in the app.",
      },
      {
        href: "/docs/food/carbs",
        label: "Carb entries",
        description:
          "What a carb entry holds in Nocturne, how to add, edit or delete one, and how carbs arrive from Loop, AAPS, Trio and the other apps that send data to your site.",
      },
      {
        href: "/docs/food/catalog",
        label: "The food catalog",
        description:
          "Keep your own list of the foods you eat, with the portion and carbs of each one. Add foods to the Nocturne catalog, mark favorites and share the household list.",
      },
      {
        href: "/docs/food/meals",
        label: "Meals & attribution",
        title: "Meals and food attribution",
        description:
          "Use the Meals page in Nocturne to see carb entries together with the insulin given for them, and to record which foods from your catalog were on the plate.",
      },
      {
        href: "/docs/food/deduplication",
        label: "Duplicate carbs",
        description:
          "When a loop and a second app both upload the same carbs, Nocturne groups the two records and shows one meal. Learn when this occurs and how to fix the rest.",
      },
    ],
  },
  {
    id: "trackers",
    title: "Trackers",
    items: [
      {
        href: "/docs/trackers",
        label: "Overview",
        title: "Trackers",
        description:
          "Track the age of a CGM sensor, infusion site, reservoir or pump battery in Nocturne, and get reminders. Trackers replace the Nightscout CAGE and SAGE pills.",
      },
      {
        href: "/docs/trackers/setting-up",
        label: "Setting up a tracker",
        description:
          "Set up a Nocturne tracker for a sensor, an infusion site or an appointment. Choose its type, how long it lasts, when to remind you and what starts it again.",
      },
      {
        href: "/docs/trackers/everyday-use",
        label: "Everyday use",
        title: "Everyday use of trackers",
        description:
          "Start a Nocturne tracker when you put on a new sensor or site, and complete it when you take it off. See the time left, or let your pump or loop do both.",
      },
    ],
  },
  {
    id: "reports",
    title: "Reports",
    items: [
      {
        href: "/docs/reports",
        label: "Overview",
        title: "Reports",
        description:
          "All the diabetes reports in Nocturne, and the question that each one answers: AGP, time in range, insulin delivery, loop analysis, sleep, trends and more.",
      },
      {
        href: "/docs/reports/executive-summary",
        label: "Executive summary",
        description:
          "The Executive summary report in Nocturne puts time in range, average glucose, estimated HbA1c and variability on one page, each with its consensus target.",
      },
      {
        href: "/docs/reports/agp",
        label: "Glucose profile (AGP)",
        description:
          "Read the Ambulatory Glucose Profile (AGP) in Nocturne. It lays all the days of a period on one 24-hour chart, so that the patterns that repeat become clear.",
      },
      {
        href: "/docs/reports/glucose-distribution",
        label: "Glucose distribution",
        description:
          "See how much time your glucose spends in each range, and how that changes with the hour of the day, in the Glucose distribution report that Nocturne makes.",
      },
      {
        href: "/docs/reports/hourly-stats",
        label: "Hourly patterns",
        description:
          "Find the hours of the day that go well and the hours that are harder. The Hourly patterns report in Nocturne compares time in range for each hour of the day.",
      },
      {
        href: "/docs/reports/readings",
        label: "Readings",
        description:
          "See every glucose reading in a period on one chart, together with your insulin and carbs. This guide explains the Readings, or day-by-day, report in Nocturne.",
      },
      {
        href: "/docs/reports/day-in-review",
        label: "Day in review",
        description:
          "Look at one day in detail in Nocturne: glucose, insulin, carbs and each decision of your loop. Learn how to move through the day and read each of the charts.",
      },
      {
        href: "/docs/reports/week-to-week",
        label: "Week to week",
        description:
          "Compare the days of the week in Nocturne. The Week to week report draws each day from Sunday to Saturday as its own glucose line on one 24-hour time axis.",
      },
      {
        href: "/docs/reports/comparison",
        label: "Comparison",
        description:
          "Put two periods side by side in Nocturne and see what changed. The Comparison report shows time in range, average glucose and other key figures for each one.",
      },
      {
        href: "/docs/reports/trends",
        label: "Trends",
        description:
          "See how your time in range changes over days, weeks or months. The Trends report in Nocturne draws one bar for each period, for up to 12 months of your data.",
      },
      {
        href: "/docs/reports/year-overview",
        label: "Year overview",
        description:
          "See each day of your year on one calendar in Nocturne, colored by the figure that you choose. Learn how to read the Year overview and how to open one day.",
      },
      {
        href: "/docs/reports/ehba1c",
        label: "Estimated HbA1c",
        description:
          "See the estimated HbA1c that Nocturne calculates for each day from your glucose readings, how the estimate works, and how to add lab results to compare it.",
      },
      {
        href: "/docs/reports/treatments",
        label: "Treatment log",
        description:
          "List, search, add and correct the records of a period in the Nocturne Treatment log: insulin doses, carbs, BG checks, notes, overrides and device events.",
      },
      {
        href: "/docs/reports/insulin-delivery",
        label: "Insulin delivery",
        description:
          "See your total daily insulin, the split between basal and bolus, and delivery by hour of the day in the Insulin delivery report that Nocturne makes for you.",
      },
      {
        href: "/docs/reports/basal-analysis",
        label: "Basal analysis",
        description:
          "See the basal rate that your pump delivered at each hour of the day, and how often your loop changed it, in the Basal rate analysis report from Nocturne.",
      },
      {
        href: "/docs/reports/idp",
        label: "Insulin dosing profile",
        description:
          "The Insulin dosing profile in Nocturne puts insulin use, glucose and pump settings together on one page that you can print and take with you to a clinic visit.",
      },
      {
        href: "/docs/reports/site-change-impact",
        label: "Site change impact",
        description:
          "See what your glucose does before and after an infusion site change. Nocturne lays all your site changes on one chart, so that a repeated pattern is clear.",
      },
      {
        href: "/docs/reports/loop-analysis",
        label: "Loop analysis",
        description:
          "See what Loop, AAPS, Trio, iAPS or OpenAPS changed, when it changed your insulin and what occurred next. An overview of the Loop analysis pages in Nocturne.",
      },
      {
        href: "/docs/reports/loop-analysis/daily-profile",
        label: "Daily profile",
        title: "Loop daily profile",
        description:
          "See what your loop does at each time of day. The Daily profile in Nocturne aligns your days in five-minute steps and shows glucose and net loop correction.",
      },
      {
        href: "/docs/reports/loop-analysis/meals-and-events",
        label: "Meals and events",
        description:
          "Align all your meals, boluses or other events at one start time in Nocturne, and compare the glucose and the loop correction that followed each kind of event.",
      },
      {
        href: "/docs/reports/loop-analysis/prediction-accuracy",
        label: "Prediction accuracy",
        title: "Loop prediction accuracy",
        description:
          "Compare the glucose that your loop predicted with the readings that followed. Nocturne shows the difference at 30, 60, 90 and 120 minutes after each forecast.",
      },
      {
        href: "/docs/reports/loop-analysis/loop-health",
        label: "Loop health",
        description:
          "See how well your loop operated in Nocturne: the time it was active, the gaps, the changes that it asked for but did not get, and the limits that it reported.",
      },
      {
        href: "/docs/reports/loop-analysis/settings-evidence",
        label: "Settings evidence",
        description:
          "Compare the basal, insulin sensitivity and carb ratio in your profile with what your data shows. Settings evidence in Nocturne is a page to take to your clinic.",
      },
      {
        href: "/docs/reports/loop-analysis/recurring-events",
        label: "Recurring events",
        description:
          "See how often eight types of event occur in your data, such as a low after a dose or a long high, and the time of day of each, in Nocturne Loop analysis.",
      },
      {
        href: "/docs/reports/data-quality",
        label: "Data quality",
        description:
          "Find CGM readings that possibly come from the sensor and not from your glucose. Review possible compression lows and other sensor problems in Nocturne reports.",
      },
      {
        href: "/docs/reports/battery",
        label: "Battery",
        description:
          "See how the batteries of your phone, pump and other devices charge and run down. The Battery report in Nocturne uses the status that your uploader app sends.",
      },
      {
        href: "/docs/reports/steps",
        label: "Step count",
        description:
          "See how active you are and what your glucose does at the same time. The Step count report in Nocturne shows the steps of each day with glucose on the same row.",
      },
      {
        href: "/docs/reports/heart-rate",
        label: "Heart rate",
        description:
          "See your heart rate through each day, with your glucose on the same row. This guide explains the figures and the chart of the Heart rate report in Nocturne.",
      },
      {
        href: "/docs/reports/sleep",
        label: "Sleep & overnight",
        description:
          "See your sleep night by night with your overnight glucose in Nocturne. Sleep data can come from Apple Health, Health Connect, Fitbit, Oura, Garmin or Samsung.",
      },
      {
        href: "/docs/reports/custom",
        label: "Custom reports",
        description:
          "Make your own diabetes report in Nocturne. Start from a question, choose the data and the charts, and save the report so that you can open it again at any time.",
      },
    ],
  },
  {
    id: "alerts",
    title: "Alerts",
    items: [
      {
        href: "/docs/alerts",
        label: "Overview",
        title: "Alerts",
        description:
          "How glucose alerts work in Nocturne. Write rules for lows, highs, fast changes, old sensors or a stopped loop, and choose who gets each alert and in what way.",
      },
      {
        href: "/docs/alerts/building-rules",
        label: "Building a rule",
        title: "Building an alert rule",
        description:
          "Make an alert rule in Nocturne step by step. Choose the type and the level, set how long to wait and the hours it applies to, and pick who gets the alert.",
      },
      {
        href: "/docs/alerts/conditions",
        label: "Conditions",
        title: "Alert conditions",
        description:
          "Every condition that a Nocturne alert rule can check: glucose, trend, rate of change, insulin, carbs, trackers, loop status and more, with the settings of each.",
      },
      {
        href: "/docs/alerts/combining",
        label: "All of, any of, NOT",
        title: "Combining alert conditions",
        description:
          "Combine conditions in one Nocturne alert rule with all of, any of, NOT and groups. Try each example in a simulator that runs the real alert engine on the page.",
      },
      {
        href: "/docs/alerts/sustained",
        label: "Conditions that must last",
        title: "Alert conditions that must last",
        description:
          "Stop alerts for one wrong sensor reading. Make a Nocturne alert condition count only after it stays true for a number of minutes, with examples you can run.",
      },
      {
        href: "/docs/alerts/when-an-alert-fires",
        label: "When an alert fires",
        description:
          "What occurs when a Nocturne alert fires: who gets it and when, how it ends, and what acknowledge, snooze, smart snooze and Do not disturb each do to the alert.",
      },
      {
        href: "/docs/alerts/recipes",
        label: "Example rules",
        title: "Example alert rules",
        description:
          "Common Nocturne alert rules to copy and change, for lows, highs, fast drops, missing readings and old sites. Each one says what it is for and what to look for.",
      },
      {
        href: "/docs/alerts/testing",
        label: "Testing rules",
        title: "Testing alert rules",
        description:
          "Test a Nocturne alert rule before you rely on it. Replay your own past readings to see when the rule fires, and send a test alert to check that it reaches you.",
      },
      {
        href: "/docs/alerts/email",
        label: "Email (Resend)",
        title: "Email alerts with Resend",
        description:
          "Send glucose alerts from Nocturne by email with Resend. Make a Resend account, verify your domain, create an API key and add it to your Nocturne server.",
      },
    ],
  },
  {
    id: "bots",
    title: "Chat bots",
    items: [
      {
        href: "/docs/bots",
        label: "Overview",
        title: "Chat bots",
        description:
          "Ask for your glucose and get alerts in Discord, Slack, Telegram or WhatsApp. Set up the Nocturne chat bots, link accounts and choose where the alerts go.",
      },
      {
        href: "/docs/bots/discord",
        label: "Discord",
        title: "Discord bot",
        description:
          "Set up the Nocturne bot for Discord. Create an application in the Discord Developer Portal, add it to your server, and get glucose and alerts in Discord.",
      },
      {
        href: "/docs/bots/slack",
        label: "Slack",
        title: "Slack bot",
        description:
          "Set up the Nocturne bot for Slack. Create a Slack app, add the bot scopes and the request URLs, and then ask for your glucose or get alerts in your workspace.",
      },
      {
        href: "/docs/bots/telegram",
        label: "Telegram",
        title: "Telegram bot",
        description:
          "Set up the Nocturne bot for Telegram. Make a bot with BotFather, add its token to your Nocturne server, and then ask for glucose or get alerts in a chat.",
      },
      {
        href: "/docs/bots/whatsapp",
        label: "WhatsApp",
        title: "WhatsApp bot",
        description:
          "Set up the Nocturne bot for WhatsApp with the Meta Cloud API. Create the Meta app, add a phone number and webhook, and get glucose and alerts in WhatsApp.",
      },
    ],
  },
  {
    id: "data-sources",
    title: "Data sources",
    items: [
      {
        href: "/docs/data-sources/labels",
        label: "Labels and status",
        description:
          "See which app, API token or connector sent each record to Nocturne, what the Active, Stopped and Quiet statuses mean, and how to find records with no source.",
      },
      {
        href: "/docs/data-sources/google-health",
        label: "Google Health",
        description:
          "Import steps, heart rate, weight, sleep, meals and fluid intake from Google Health to Nocturne, and set up the Google OAuth client that your server needs.",
      },
      {
        href: "/docs/data-sources/oura",
        label: "Oura",
        description:
          "Import sleep, heart rate and steps from an Oura ring to Nocturne. Request the free data export from Oura and add the ZIP file, with no Oura membership.",
      },
    ],
  },
  {
    id: "configuration",
    title: "Configuration",
    items: [
      {
        href: "/docs/configuration",
        label: "Configuration guide",
        description:
          "The environment variables of a self-hosted Nocturne server: the domain, database connections, secrets, telemetry, chat bots, and where to set each of them.",
      },
      {
        href: "/docs/usage-report",
        label: "Usage report",
        description:
          "What the daily usage report of a Nocturne server contains, which part is always sent to the project, and how an administrator can opt out of usage tracking.",
      },
      {
        href: "/docs/page-counts",
        label: "Page counts",
        description:
          "How Nocturne counts the pages that people open on a server, what the counts contain, how to read them through the API, and how to opt out of usage tracking.",
      },
      {
        href: "/docs/updates",
        label: "Database updates as a separate step",
        description:
          "Apply Nocturne database migrations as a separate step before the new version starts. For operators who run more than one API instance or overlap two versions.",
      },
    ],
  },
  {
    id: "observability",
    title: "Observability",
    items: [
      {
        href: "/docs/observability",
        label: "OpenTelemetry",
        description:
          "Send traces, metrics and logs from Nocturne to an OpenTelemetry collector. Set the OTLP endpoint for Docker Compose or Helm, and see what each container sends.",
      },
    ],
  },
  {
    id: "windows-widget",
    title: "Windows widget",
    items: [
      {
        href: "/docs/windows-widget",
        label: "Overview & setup",
        title: "Windows 11 widget",
        description:
          "Put your live glucose on the Windows 11 Widgets Board. Install the Nocturne widget, connect it to your own or a hosted site, and choose from three sizes.",
      },
    ],
  },
  {
    id: "browser-extension",
    title: "Browser extension",
    items: [
      {
        href: "/docs/browser-extension",
        label: "Overview & setup",
        title: "Browser extension",
        description:
          "See your current glucose on the Chrome or Firefox toolbar, and get Nocturne alerts as browser notifications. Install the extension and connect it to your site.",
      },
    ],
  },
  {
    id: "pebble",
    title: "Pebble watchface",
    items: [
      {
        href: "/docs/pebble",
        label: "Overview & setup",
        title: "Pebble watchface",
        description:
          "See your current glucose on a Pebble watch, with its trend arrow, a 3-hour graph, and insulin and carbs on board. Connect the watchface to your Nocturne site.",
      },
      {
        href: "/docs/pebble-authors",
        label: "For watchface authors",
        title: "Nocturne values for watchface authors",
        description:
          "Show glucose, trend, insulin and carbs on board from Nocturne on your own Pebble watchface: the names, shapes and units of the plugin, and how old values behave.",
      },
    ],
  },
  {
    id: "samsung-tv",
    title: "Samsung TV app",
    items: [
      {
        href: "/docs/samsung-tv",
        label: "Overview & setup",
        title: "Samsung TV app",
        description:
          "See Nocturne alerts on a Samsung TV over what is playing, and your glucose in the app. Install it from a computer while it is not in Samsung's store yet.",
      },
    ],
  },
  {
    id: "connecting-apps",
    title: "Connecting apps",
    items: [
      {
        href: "/docs/connecting-apps",
        label: "App authorization (PKCE)",
        title: "App authorization with OAuth",
        description:
          "Connect your own app to Nocturne with OAuth 2.0 and PKCE. Register the client, ask for scopes, get a token and read glucose entries for a user, step by step.",
      },
      {
        href: "/docs/connecting-apps/device-flow",
        label: "Mobile & device flow",
        title: "Mobile and device flow",
        description:
          "Connect a mobile app or a device with limited input to Nocturne. The OAuth 2.0 device flow lets the user approve it on a second screen with a short code.",
      },
      {
        href: "/docs/connecting-apps/aid-app-keys",
        label: "API keys for AID apps",
        description:
          "The permissions to give a Nocturne API key for Loop, Trio, AAPS, iAPS and xDrip+, how to create the key and revoke it, and what to do about a 401 or 403 error.",
      },
      {
        href: "/docs/connecting-apps/n8n",
        label: "n8n & automation tools",
        title: "n8n and automation tools",
        description:
          "Connect Nocturne to n8n and other automation tools. Turn on a lamp when an alert starts, and read the latest glucose, with a webhook and a Nocturne API token.",
      },
      {
        href: "/docs/connecting-apps/alexa",
        label: "Alexa",
        description:
          "Ask Alexa for your glucose, loop status and more from your Nocturne site. Make your own Alexa skill in a free Amazon account, or move one from Nightscout.",
      },
    ],
  },
  {
    id: "sdks",
    title: "SDKs",
    items: [
      {
        href: "/docs/sdks",
        label: "Official SDKs",
        description:
          "Official Nocturne SDKs for the V4 API, with typed models and request methods. Find the package and the install command for your programming language here.",
      },
    ],
  },
  {
    id: "ai-skills",
    title: "AI agents",
    items: [
      {
        href: "/docs/ai-skills",
        label: "Agent skills",
        description:
          "Skills that teach Claude, Codex, Gemini CLI, Copilot, Cursor and other AI agents to install Nocturne, connect data, write alert rules and call the API.",
      },
    ],
  },
  {
    id: "api-reference",
    title: "API reference",
    items: [
      {
        href: "/scalar",
        label: "Interactive API docs",
        title: "API reference",
        description:
          "Interactive reference for the Nocturne API: the native V4 API and the Nightscout-compatible V1, V2 and V3 endpoints, with schemas and example requests to try.",
      },
    ],
  },
];

/** Docs pages that are served but have no place in the sidebar. */
export const DOCS_PAGES_OUTSIDE_NAV: DocsPage[] = [
  {
    href: "/docs/windows-widget-privacy",
    title: "Windows widget privacy policy",
    description:
      "The privacy policy of the Nocturne Windows 11 widget: the data it reads, where it keeps your sign-in tokens, and the one server that it sends requests to.",
  },
  {
    href: "/docs/browser-extension-privacy",
    title: "Browser extension privacy policy",
    description:
      "The privacy policy of the Nocturne extension for Chrome and Firefox: the data it reads, what it keeps in your browser, and the one site that it connects to.",
  },
  {
    href: "/docs/pebble-privacy",
    title: "Pebble watchface privacy policy",
    description:
      "The privacy policy of the Nocturne watchface for Pebble: the data it reads, what stays on your phone and your watch, and the one site that it connects to.",
  },
];
