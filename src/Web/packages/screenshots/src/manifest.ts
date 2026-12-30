import { createHmac } from "node:crypto";
import type { Locator, Page } from "@playwright/test";
import { TOKEN_APPS, TOKEN_APP_PARAMETER } from "@nocturne/app/constants/token-apps";
import { stringField } from "./json.js";
import type { ArrangeContext, ScreenshotDefinition } from "./types.js";

/** Rich enough that the public view is worth a screenshot; still short of everything on offer. */
const SHARED_CATEGORIES = ["glucose.read", "treatments.read", "devices.read"];

/** Turns the tenant's public link on, widens what it shows, and hands back the link to navigate to. */
async function openPublicShare({ fetch }: ArrangeContext): Promise<Record<string, string>> {
  const rotated = await fetch("/api/v4/share/rotate", { method: "POST" });
  await fetch("/api/v4/share/scopes", { method: "PUT", body: { scopes: SHARED_CATEGORIES } });
  await fetch("/api/v4/share/full-history", { method: "PUT", body: { fullHistory: true } });

  const shareUrl = stringField(rotated, "url");
  if (!shareUrl) throw new Error("rotating the share link returned no URL");
  return { shareUrl };
}

/** A link as the card makes it when a person turns it on, without the changes of another entry. */
async function openNewPublicLink({ fetch }: ArrangeContext): Promise<Record<string, string>> {
  await fetch("/api/v4/share", { method: "DELETE" });
  await fetch("/api/v4/share/rotate", { method: "POST" });
  return {};
}

/**
 * The redacted address is what the card rests on, so a share arranged through the API is already in
 * the state worth photographing, and the image no longer changes every capture the way a minted
 * address did.
 */
async function settledPublicLink(page: Page): Promise<void> {
  await page.getByTestId("public-access-url-redacted").waitFor();
}

async function inviteAGuest({ fetch }: ArrangeContext): Promise<Record<string, string>> {
  await fetch("/api/v4/guest-links", { method: "POST", body: { label: "School nurse" } });
  return {};
}

/**
 * Registers the example app of the Connecting your app guide, so the consent screen names it. The
 * guide's PKCE challenge is RFC 7636's worked example; the screen only shows that one was sent.
 */
async function registerGuideApp({ fetch }: ArrangeContext): Promise<Record<string, string>> {
  const registered = await fetch("/api/oauth/register", {
    method: "POST",
    body: {
      client_name: "GlucoTracker",
      software_id: "com.example.glucotracker",
      redirect_uris: ["com.example.glucotracker:/oauth/callback"],
      scope: "glucose.read treatments.read",
    },
  });
  const clientId = stringField(registered, "client_id");
  if (!clientId) throw new Error("registering the example app returned no client_id");
  return { clientId };
}

/**
 * Clicks `trigger` until `opened` appears. The settle check cannot tell a server-rendered page from
 * a hydrated one, and a click that lands before hydration is dropped without a trace. Only for a
 * trigger that opens and never closes: once `opened` shows, or `trigger` is gone, it stops
 * clicking.
 */
async function openWith(trigger: Locator, opened: Locator): Promise<void> {
  for (let attempt = 0; attempt < 10; attempt++) {
    if (await opened.isVisible()) return;
    if (await trigger.isVisible()) await trigger.click();
    try {
      await opened.waitFor({ timeout: 3000 });
      return;
    } catch {
      // Not hydrated yet; click again.
    }
  }
  await opened.waitFor();
}

/**
 * The name {@link sensorTrackerWithThresholds} saves its definition under, for the prepares to find
 * it.
 */
const THRESHOLD_TRACKER_NAME = "10-day sensor";

/**
 * The seeded trackers carry no notification thresholds, so the editor would open on an empty
 * ladder. This one is a new definition rather than thresholds added to a seeded one: with no
 * instance running it can never fire, so no alert raised by the arrangement reaches a later
 * capture.
 */
async function sensorTrackerWithThresholds({
  fetch,
}: ArrangeContext): Promise<Record<string, string>> {
  // Two entries photograph this editor in one tenant; a second copy would make its Edit button ambiguous.
  const existing = await fetch("/api/v4/trackers/definitions");
  if (
    Array.isArray(existing) &&
    existing.some((d) => stringField(d, "name") === THRESHOLD_TRACKER_NAME)
  )
    return {};

  await fetch("/api/v4/trackers/definitions", {
    method: "POST",
    body: {
      name: THRESHOLD_TRACKER_NAME,
      category: "Sensor",
      mode: "Duration",
      lifespanHours: 240,
      triggerEventTypes: ["Sensor Start"],
      dashboardVisibility: "Always",
      notificationThresholds: [
        { urgency: "Info", hours: -24, description: "Sensor ends tomorrow", displayOrder: 0 },
        { urgency: "Warn", hours: -2, description: "Change the sensor soon", displayOrder: 1 },
        { urgency: "Urgent", hours: 240, description: "Sensor has expired", displayOrder: 2 },
      ],
    },
  });
  return {};
}

async function openThresholdTrackerEditor(page: Page): Promise<void> {
  const edit = page.getByRole("button", { name: `Edit ${THRESHOLD_TRACKER_NAME}` });
  await openWith(page.getByRole("tab", { name: /Definitions/ }), edit);
  await openWith(edit, page.getByTestId("tracker-editor"));
}

/**
 * Centres one section of the tracker editor in the editor's own scroll area, once the editor's
 * height has stopped changing. The editor fills in after it opens, so a section scrolled into view
 * before then could end with its foot under the editor's lower edge, and the capture showed the
 * backdrop below it.
 */
async function centreInTrackerEditor(page: Page, testId: string): Promise<void> {
  await openThresholdTrackerEditor(page);
  await page.waitForFunction(
    () => {
      const editor = document.querySelector<HTMLElement>('[data-testid="tracker-editor"]');
      if (!editor) return false;
      const height = String(editor.scrollHeight);
      const steady =
        height === editor.dataset.captureHeight ? Number(editor.dataset.captureSteady ?? 0) + 1 : 0;
      editor.dataset.captureHeight = height;
      editor.dataset.captureSteady = String(steady);
      return steady >= 5;
    },
    undefined,
    { polling: 200 }
  );
  await page.getByTestId(testId).evaluate((el) => {
    const scroller = el.closest('[data-testid="tracker-editor"]')!;
    const section = el.getBoundingClientRect();
    const view = scroller.getBoundingClientRect();
    scroller.scrollTop += section.top - view.top - (view.height - section.height) / 2;
  });
}

/**
 * Hides every child of `container` that matches none of `keep`. A Loop Analysis page draws its
 * charts as one stack, and only the last chart in it labels the time axis they share: this shows
 * one chart over that last chart, where a clip of the whole stack would be taller than the docs
 * column can show legibly.
 */
async function showOnly(page: Page, container: string, keep: string[]): Promise<void> {
  await page.addStyleTag({
    content: `${container} > :not(${keep.join(", ")}) { display: none !important; }`,
  });
}

/** The row of "Create API token" that sets a permission, and its level, in the words of the box. */
const TOKEN_ROWS: Record<
  (typeof TOKEN_APPS)[keyof typeof TOKEN_APPS]["scopes"][number],
  { row: string; level: string }
> = {
  "glucose.read": { row: "Blood glucose", level: "Read" },
  "*": { row: "All permissions", level: "Full access" },
};

/**
 * Waits until the box shows the label and the permissions that the picture is about, so that a
 * capture of any other state fails.
 */
async function showsToken(
  page: Page,
  label: string,
  set: readonly { row: string; level: string }[]
): Promise<void> {
  const dialog = page.getByTestId("api-token-dialog");
  await dialog.locator("#token-label").waitFor();
  if ((await dialog.locator("#token-label").inputValue()) !== label)
    throw new Error(`the label of the token is not "${label}"`);

  const rows = dialog.locator('[data-testid="api-token-permissions"] button[aria-label]');
  const shown = await rows.evaluateAll((buttons) =>
    buttons.map((button) => ({
      row: button.getAttribute("aria-label") ?? "",
      level: button.textContent.trim(),
    }))
  );
  // All permissions sets the level of each other row, so only its own is the choice of the person.
  const chosen = shown.filter(
    ({ row, level }) =>
      level !== "No access" &&
      (row === "All permissions" || !set.some((s) => s.row === "All permissions"))
  );
  if (JSON.stringify(chosen) !== JSON.stringify(set))
    throw new Error(`the token for ${label} has ${JSON.stringify(chosen)}`);
}

/** The face the sample data seeds; {@link aSecondClockFace} adds another beside it. */
const SEEDED_CLOCK_NAME = "Bedside Clock";
const SECOND_CLOCK_NAME = "Kitchen display";

async function clockFaces({ fetch }: ArrangeContext): Promise<unknown[]> {
  const faces = await fetch("/api/v4/clockfaces");
  return Array.isArray(faces) ? faces : [];
}

async function seededClockFace(context: ArrangeContext): Promise<Record<string, string>> {
  const face = (await clockFaces(context)).find(
    (f) => stringField(f, "name") === SEEDED_CLOCK_NAME
  );
  const clockId = stringField(face, "id");
  if (!clockId) throw new Error(`the seeded tenant has no "${SEEDED_CLOCK_NAME}" clock face`);
  return { clockId };
}

/** A list of one face reads as a placeholder; a second, made from the starter face, reads as a list. */
async function aSecondClockFace(context: ArrangeContext): Promise<Record<string, string>> {
  const faces = await clockFaces(context);
  if (!faces.some((f) => stringField(f, "name") === SECOND_CLOCK_NAME)) {
    await context.fetch("/api/v4/clockfaces", {
      method: "POST",
      body: { name: SECOND_CLOCK_NAME },
    });
  }
  return {};
}

const BASE32_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
const TOTP_PERIOD_SECONDS = 30;
const TOTP_DIGITS = 6;

function decodeBase32(secret: string): Buffer {
  let bits = "";
  for (const character of secret.toUpperCase()) {
    const value = BASE32_ALPHABET.indexOf(character);
    // Skipping the character instead would decode the enrolment secret to a different key and
    // fail as a wrong six digits, which says nothing about where the corruption came from.
    if (value < 0) throw new Error(`"${character}" is not a base32 character`);
    bits += value.toString(2).padStart(5, "0");
  }

  const bytes: number[] = [];
  for (let offset = 0; offset + 8 <= bits.length; offset += 8) {
    bytes.push(Number.parseInt(bits.slice(offset, offset + 8), 2));
  }
  return Buffer.from(bytes);
}

/**
 * RFC 6238 over RFC 4226, standing in for the authenticator app the enrolment expects. Enrolment is
 * the only way to reach the sign-in step that asks for a code, and it runs through the same two
 * endpoints a user's would.
 */
function authenticatorCode(base32Secret: string): string {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 1000 / TOTP_PERIOD_SECONDS)));

  const digest = createHmac("sha1", decodeBase32(base32Secret)).update(counter).digest();
  const offset = digest[digest.length - 1] & 0x0f;
  const truncated = digest.readUInt32BE(offset) & 0x7fff_ffff;
  return String(truncated % 10 ** TOTP_DIGITS).padStart(TOTP_DIGITS, "0");
}

async function enrolAuthenticator({ fetch }: ArrangeContext): Promise<Record<string, string>> {
  const setup = await fetch("/api/auth/totp/setup", { method: "POST" });
  const secret = stringField(setup, "base32Secret");
  const challengeToken = stringField(setup, "challengeToken");
  if (!secret || !challengeToken)
    throw new Error("TOTP setup returned no secret or challenge token");
  await fetch("/api/auth/totp/verify-setup", {
    method: "POST",
    body: {
      challengeToken,
      code: authenticatorCode(secret),
      label: "Authenticator app",
    },
  });
  return {};
}

/**
 * Reaches the authenticator step of sign-in, which exists only behind a passkey assertion the
 * account has actually completed. A CDP virtual authenticator registers a credential while the
 * owner is signed in, then signs in again with it; Chromium scopes that authenticator to the debug
 * session, so both halves have to happen on this page rather than in a context of their own.
 */
async function signInToTheAuthenticatorStep(page: Page): Promise<void> {
  const { origin } = new URL(page.url());
  const cdp = await page.context().newCDPSession(page);
  await cdp.send("WebAuthn.enable", { enableUI: false });
  await cdp.send("WebAuthn.addVirtualAuthenticator", {
    options: {
      protocol: "ctap2",
      transport: "internal",
      hasResidentKey: true,
      hasUserVerification: true,
      isUserVerified: true,
      automaticPresenceSimulation: true,
    },
  });

  // Standing up a signed-in browser is the one dev-only step here — the same one every owner
  // session takes. What follows is the app's own: a real passkey registration, then a real
  // assertion against it, which is what raises the challenge being photographed.
  await page.goto(`${origin}/api/v4/dev-only/auth/login?redirect=%2Fsettings%2Faccount`, {
    waitUntil: "domcontentloaded",
  });
  await page.getByRole("button", { name: "Add passkey" }).click();
  const skipLabel = page.getByRole("button", { name: "Skip" });
  await skipLabel.click();
  // The dialog closes only once the credential is stored, so this is the registration's receipt.
  await skipLabel.waitFor({ state: "detached" });

  await page.context().clearCookies();
  await page.goto(`${origin}/auth/login`, { waitUntil: "domcontentloaded" });
  await page.getByTestId("passkey-sign-in").click();
  await page.getByTestId("authenticator-step").waitFor();
}

async function seededAlertRule(
  { fetch }: ArrangeContext,
  name: string
): Promise<Record<string, string>> {
  const rules = await fetch("/api/v4/alert-rules");
  const rule = Array.isArray(rules)
    ? rules.find((r) => stringField(r, "name") === name)
    : undefined;
  const ruleId = stringField(rule, "id");
  if (!ruleId) throw new Error(`the seeded tenant has no "${name}" alert rule`);
  return { ruleId };
}

const seededLowRule = (context: ArrangeContext) => seededAlertRule(context, "Low");

interface WireCondition {
  type: string;
  [payload: string]: unknown;
}

const glucose = (operator: "<" | ">", value: number): WireCondition => ({
  type: "threshold",
  threshold: { operator, value },
});

/** The condition schema a stored tree names at its root (docs/alerts/engine-semantics.md §1.2). */
const SCHEMA_VERSION = 2;

/** `tree` as a stored root: naming its schema. */
function rooted(tree: unknown): unknown {
  return typeof tree === "object" && tree !== null
    ? { schema_version: SCHEMA_VERSION, ...tree }
    : tree;
}

const inApp = { channelType: "in_app" };

/**
 * Created disabled: the rules exist to be photographed, and one the engine evaluated against the
 * seeded readings could raise a live alert over every capture after it. The switch that shows it is
 * on the Name and severity card, which none of these entries photograph.
 */
async function createAlertRule(
  { fetch }: ArrangeContext,
  rule: {
    name: string;
    severity: "critical" | "warning" | "info";
    condition: WireCondition;
    channels?: Record<string, unknown>[];
    autoResolve?: WireCondition;
    clientConfiguration?: Record<string, unknown>;
  }
): Promise<Record<string, string>> {
  const { type, [type]: conditionParams } = rule.condition;
  const created = await fetch("/api/v4/alert-rules", {
    method: "POST",
    body: {
      name: rule.name,
      severity: rule.severity,
      isEnabled: false,
      conditionType: type,
      conditionParams: rooted(conditionParams),
      channels: rule.channels ?? [inApp],
      autoResolveEnabled: rule.autoResolve !== undefined,
      autoResolveParams: rooted(rule.autoResolve),
      clientConfiguration: rule.clientConfiguration,
    },
  });
  const ruleId = stringField(created, "id");
  if (!ruleId) throw new Error(`creating the "${rule.name}" alert rule returned no id`);
  return { ruleId };
}

// Left without a time zone, as the editor shows it once the zone is cleared back to the profile's,
// so the picture does not carry the capture browser's own zone.
const lowOvernight = (context: ArrangeContext) =>
  createAlertRule(context, {
    name: "Low overnight",
    severity: "warning",
    condition: {
      type: "composite",
      composite: {
        operator: "and",
        conditions: [
          { type: "sustained", sustained: { minutes: 20, child: glucose("<", 70) } },
          { type: "time_of_day", time_of_day: { from: "22:00", to: "07:00" } },
        ],
      },
    },
    channels: [
      inApp,
      {
        channelType: "webhook",
        destination: "https://home.example.com/nocturne",
        destinationLabel: "Home automation",
      },
    ],
  });

const fallingTowardLow = (context: ArrangeContext) =>
  createAlertRule(context, {
    name: "Falling toward low",
    severity: "warning",
    condition: {
      type: "composite",
      composite: {
        operator: "or",
        conditions: [
          glucose("<", 70),
          {
            type: "composite",
            composite: {
              operator: "and",
              conditions: [
                glucose("<", 100),
                { type: "rate_of_change", rate_of_change: { operator: "<=", value: -2 } },
              ],
            },
          },
        ],
      },
    },
  });

// The docs' own auto-resolve example: one that closes the alert while it still holds. The inverse
// of the condition would close it no sooner than the condition itself does.
const highThatClearsItself = (context: ArrangeContext) =>
  createAlertRule(context, {
    name: "High, until it is coming down",
    severity: "warning",
    condition: glucose(">", 250),
    autoResolve: {
      type: "sustained",
      sustained: {
        minutes: 15,
        child: { type: "rate_of_change", rate_of_change: { operator: "<=", value: -1 } },
      },
    },
  });

const lowWithSmartSnooze = (context: ArrangeContext) =>
  createAlertRule(context, {
    name: "Low",
    severity: "warning",
    condition: glucose("<", 70),
    clientConfiguration: {
      snooze: {
        defaultMinutes: 15,
        options: [5, 15, 30, 60],
        maxCount: 3,
        smartSnooze: true,
        smartSnoozeExtendMinutes: 15,
        conditions: [
          { schema_version: SCHEMA_VERSION, type: "trend", trend: { bucket: "rising" } },
        ],
      },
    },
  });

async function quietHours({ fetch }: ArrangeContext): Promise<Record<string, string>> {
  await fetch("/api/v4/tenant-alert-settings", {
    method: "PUT",
    body: {
      dndManualActive: true,
      dndScheduleEnabled: true,
      dndScheduleStart: "22:00:00",
      dndScheduleEnd: "07:00:00",
    },
  });
  return {};
}

/**
 * The replay starts playing by itself once its chart has data and sweeps the window over twelve
 * seconds, so only the playhead standing at the far end is a frame that comes out the same twice.
 */
async function replayPlayedThrough(page: Page): Promise<void> {
  await page.waitForFunction(
    () =>
      document.querySelector('[data-testid="playback-tick-strip"] line')?.getAttribute("x1") ===
      "100"
  );
}

/** Opens Add a connection on the Connectors and apps page, and goes to `step` if one is given. */
async function openAddConnection(page: Page, step?: string): Promise<void> {
  const dialog = page.getByTestId("add-connection-dialog");
  await openWith(page.getByRole("button", { name: "Add a connection" }), dialog);
  if (step) await openWith(dialog.getByText(step, { exact: true }), dialog.getByRole("searchbox"));
  // The pointer stays where it clicked, and would leave a row of the list highlighted.
  await page.mouse.move(0, 0);
}

/** The address readers see in the docs, in place of the seeded tenant's. */
const EXAMPLE_SITE = "https://nocturne.example.com";

/**
 * Waits for an app's setup box and shows {@link EXAMPLE_SITE} in it. The box focuses its copy
 * button on open, whose ring would read as a pressed button.
 */
async function openUploaderSetup(
  page: Page,
  ready = page.getByTestId("uploader-setup-dialog")
): Promise<void> {
  await ready.waitFor();
  await page.evaluate(() => {
    if (document.activeElement instanceof HTMLElement) document.activeElement.blur();
  });
  await showExampleSite(page);
}

/** Shows {@link EXAMPLE_SITE} wherever the page prints its own origin. */
async function showExampleSite(page: Page): Promise<void> {
  await page.evaluate(
    ({ from, to }) => {
      const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode(); node; node = walker.nextNode()) {
        if (node.nodeValue?.includes(from)) node.nodeValue = node.nodeValue.replaceAll(from, to);
      }
      for (const input of document.querySelectorAll("input")) {
        if (input.value.includes(from)) input.value = input.value.replaceAll(from, to);
      }
    },
    { from: new URL(page.url()).origin, to: EXAMPLE_SITE }
  );
}

/**
 * The cloud connectors the connecting guides cover, as a new reader first meets them: the
 * Credentials card before a login is saved. Dexcom has its own entries, which the portal's docs
 * embed; CareLink signs in through its own browser panel. `account` names the sign-in field by its
 * schema key.
 */
const CLOUD_CONNECTORS: {
  id: string;
  name: string;
  account: "username" | "email";
  fields: string;
}[] = [
  {
    id: "librelinkup",
    name: "LibreLinkUp",
    account: "username",
    fields: "Username, Patient ID and Password",
  },
  {
    id: "eversense",
    name: "Eversense",
    account: "username",
    fields: "Username, Patient username and Password",
  },
  { id: "glooko", name: "Glooko", account: "email", fields: "Email and Password" },
  {
    id: "tidepool",
    name: "Tidepool",
    account: "username",
    fields: "Username, optional Shared user ID and Password",
  },
  {
    id: "mylife",
    name: "mylife",
    account: "username",
    fields: "Username, Patient ID and Password",
  },
  { id: "twiist", name: "twiist", account: "username", fields: "Username and Password" },
];

/** The phone apps the connecting guides cover that take a Nocturne URL and an API token. */
const TOKEN_UPLOADERS: { id: string; name: string }[] = [
  { id: "loop", name: "Loop" },
  { id: "trio", name: "Trio" },
  { id: "iaps", name: "iAPS" },
  { id: "xdrip4ios", name: "xDrip4iOS" },
  { id: "juggluco", name: "Juggluco" },
];

/**
 * The screenshots the documentation embeds, by id. An id is a permanent handle: renaming one breaks
 * every page that already points at it, so add rather than rename.
 */
export const definitions: ScreenshotDefinition[] = [
  // First, so the browser has no signed-in context yet: an owner session open elsewhere in the
  // same browser leaves the share host answering with the sign-in page instead of the shared
  // dashboard.
  {
    id: "share-anonymous-view",
    route: "{shareUrl}",
    scenario: "patient",
    session: "anonymous",
    arrange: openPublicShare,
    // Both the sign-in page and the shared dashboard are settled pages, so only the account
    // menu's signed-out state tells the runner it is photographing the right one.
    prepare: async (page) => {
      await page.getByTestId("sign-in-link").waitFor();
    },
    alt: "What someone who opens your public link sees without signing in: the same home screen with the latest reading, the graph and the summary panels, and a Sign in button where your own account menu would be.",
  },
  {
    id: "dashboard-overview",
    route: "/",
    scenario: "patient",
    alt: "The Nocturne home screen. A large number shows the most recent glucose reading with an arrow for which way it is heading, and a graph underneath plots the readings from the last few hours alongside markers for insulin doses and meals.",
  },
  {
    id: "first-run",
    route: "/",
    scenario: "first-run",
    alt: 'The Nocturne home screen on a brand new site, before any device or app has sent readings. The graph is empty and every panel reads zero or "No data available".',
  },
  {
    id: "connect-data-source",
    route: "/setup/connect-data",
    scenario: "first-run",
    alt: "The Connect a Data Source step of setup. Each service Nocturne can collect readings from, and each phone app that can send readings to it, is listed as a tile you pick from.",
  },
  // Both clip to a single card because at docs-column width a page-wide shot of this route
  // shrinks the credentials boxes past the point where the callouts over them can be read.
  {
    id: "connector-dexcom-credentials",
    route: "/settings/connectors/dexcom",
    scenario: "patient",
    clip: '[data-testid="connector-credentials"]',
    alt: "The Credentials panel of the Dexcom connection page, holding the boxes for the Dexcom Share username and password that Nocturne signs in with.",
    anchors: {
      username: '[data-testid="connector-credentials"] input:not([type="password"])',
      password: '[data-testid="connector-credentials"] input[type="password"]',
    },
  },
  {
    id: "connector-dexcom-enable",
    route: "/settings/connectors/dexcom",
    scenario: "patient",
    clip: '[data-testid="connector-enable"]',
    alt: "The Enable Connector card of the Dexcom connection page, with a switch that turns collection on or off.",
  },
  ...CLOUD_CONNECTORS.map(({ id, name, account, fields }): ScreenshotDefinition => ({
    id: `connector-${id}-credentials`,
    route: `/settings/connectors/${id}`,
    scenario: "patient",
    clip: '[data-testid="connector-credentials"]',
    alt: `The Credentials panel of the ${name} connection page before it is set up, marked Not configured. It holds the ${fields} boxes that Nocturne signs in to ${name} with.`,
    anchors: {
      account: `[data-testid="connector-credentials"] [data-connector-field="${account}"] input`,
      password: '[data-testid="connector-credentials"] [data-connector-field="password"] input',
    },
  })),
  {
    id: "connections-add",
    route: "/settings/connectors",
    scenario: "patient",
    prepare: (page) => openAddConnection(page),
    clip: '[data-testid="add-connection-dialog"]',
    alt: "The Add a connection box, which asks where the data is now. It offers two choices: An app on your phone or computer, which sends data to Nocturne, and A cloud account, which Nocturne fetches data from.",
  },
  {
    id: "connections-add-cloud",
    route: "/settings/connectors",
    scenario: "patient",
    prepare: (page) => openAddConnection(page, "A cloud account"),
    clip: '[data-testid="add-connection-dialog"]',
    alt: "The cloud account step of Add a connection. A Back button and a search box sit above the list of services Nocturne can fetch data from, each with its logo and a line on what it collects.",
  },
  {
    id: "connections-add-manual",
    route: "/settings/connectors",
    scenario: "patient",
    prepare: async (page) => {
      await openAddConnection(page, "An app on your phone or computer");
      await page.getByTestId("add-connection-manual").scrollIntoViewIfNeeded();
      await showExampleSite(page);
    },
    clip: '[data-testid="add-connection-manual"]',
    alt: "The Set up manually part of Add a connection, under the list of apps. It offers Create API token, for an app that uses a token to send or read data, and Enter a device code, for an app that shows a code. Under them, API information gives the base URL of this site to enter in an app, with a button to copy it.",
    anchors: {
      "create-token": '[data-testid="add-connection-create-token"]',
      "device-code": '[data-testid="add-connection-device-code"]',
      "base-url": '[data-testid="add-connection-base-url"]',
    },
  },
  {
    id: "api-token-create",
    route: "/settings/connectors",
    scenario: "patient",
    prepare: async (page) => {
      await openAddConnection(page, "An app on your phone or computer");
      await openWith(
        page.getByTestId("add-connection-create-token"),
        page.getByTestId("api-token-dialog")
      );
    },
    clip: '[data-testid="api-token-dialog"]',
    alt: "The Create API token box. A Label box takes a name to know the token by later, such as xDrip uploader. Under Permissions, All health data is already set to Read & write, and the list under it gives each kind of health data and each platform area a setting of its own.",
    anchors: {
      label: "#token-label",
      permissions: '[data-testid="api-token-permissions"] [aria-label="All health data"]',
    },
  },
  ...Object.entries(TOKEN_APPS).map(([id, { label, scopes }]): ScreenshotDefinition => {
    const set = scopes.map((scope) => TOKEN_ROWS[scope]);
    const full = scopes.some((scope) => scope === "*");
    return {
      id: `api-token-${id}`,
      route: `/settings/connectors?${TOKEN_APP_PARAMETER}=${id}`,
      scenario: "patient",
      // The row that gives full access is the last one of the box.
      viewport: full ? "desktop-full" : "desktop",
      prepare: (page) => showsToken(page, label, set),
      clip: '[data-testid="api-token-dialog"]',
      alt: `The Create API token box. The label is ${label}. ${set.map(({ row, level }) => `${row} is set to ${level}`).join(", ")}${full ? ", which covers all other permissions" : ", and no other permission is set"}.`,
    };
  }),
  ...TOKEN_UPLOADERS.map(({ id, name }): ScreenshotDefinition => ({
    id: `uploader-setup-${id}`,
    route: `/settings/connectors?connect=${id}`,
    scenario: "patient",
    prepare: (page) => openUploaderSetup(page),
    clip: '[data-testid="uploader-setup-dialog"]',
    alt: `The Configure ${name} box, opened from a link to this app's setup. Under Connection details it gives the Nocturne URL of this site with a button to copy it, and a Create API token button that makes a token for ${name} with read and write access to health data, shown once to copy into the app.`,
    anchors: {
      url: '[data-testid="uploader-setup-url"]',
      "create-token": '[data-testid="uploader-setup-create-token"]',
    },
  })),
  {
    id: "uploader-setup-aaps",
    route: "/settings/connectors?connect=aaps",
    scenario: "patient",
    prepare: (page) => openUploaderSetup(page),
    clip: '[data-testid="uploader-setup-dialog"]',
    alt: "The Configure AndroidAPS box. At the top, Connect AAPSClient with a QR code has a Make QR code button for a follower phone running AAPSClient, and a switch that lets that phone send commands to the AAPS phone. Under Connection details it gives the Nocturne URL of this site with a button to copy it, a Create API token button that makes a token with read and write access to health data, and a note on where AAPS takes the two: Nightscout URL and NS access token, in the NSClient V3 settings.",
    anchors: {
      url: '[data-testid="uploader-setup-url"]',
      "create-token": '[data-testid="uploader-setup-create-token"]',
    },
  },
  {
    id: "uploader-setup-xdrip",
    route: "/settings/connectors?connect=xdrip",
    scenario: "patient",
    prepare: (page) =>
      openUploaderSetup(
        page,
        page.getByTestId("uploader-setup-dialog").getByAltText("QR code to connect xDrip+")
      ),
    clip: '[data-testid="uploader-setup-dialog"]',
    alt: "The Configure xDrip+ box as a computer shows it. Under Quick connect, a QR code to scan with the camera of the phone that runs xDrip+, which opens xDrip+ and asks it to connect to this site. Under it, a box takes the authorization code that xDrip+ can show, and a status line says Nocturne is waiting for data from xDrip+. Connection details start below.",
  },
  {
    id: "device-code-entry",
    route: "/oauth/device",
    scenario: "patient",
    clip: '[data-testid="device-code-card"]',
    alt: "The Link a device page. It asks for the code shown on your device, in one box shaped like XXXX-YYYY, with a button to continue.",
    anchors: {
      code: '[data-testid="device-code-card"] input',
    },
  },
  {
    id: "carb-entry-edit",
    route: "/reports/treatments",
    scenario: "patient",
    // The Carbs tab first, so the row opened is a carb entry rather than whatever the seeded
    // data happens to have logged most recently.
    prepare: async (page) => {
      await page.getByRole("tab", { name: /Carbs/ }).click();
      await page.getByTestId("treatment-row").first().click();
      await page.getByLabel("Absorption Time (min)").waitFor();
    },
    clip: '[data-testid="treatment-edit-dialog"]',
    // The amount and the time come from the seeded data, so this one image differs every capture.
    alt: "The Edit Record box for a carb entry. A line across the top gives when it was recorded and which app and device sent it; under that are the date and time, the grams of carbohydrate, and boxes for absorption time and carb time, both left empty by a source that reported neither. A Linked Records list at the bottom shows the other records written as part of the same event.",
  },
  {
    id: "food-catalog",
    route: "/food",
    scenario: "patient",
    // The list loads itself after hydration rather than through the route, and a settled empty
    // card looks exactly like a settled full one to the runner. A row is the proof the page is
    // finished, and without it a capture can come back reading "Loading food database".
    prepare: async (page) => {
      await page.getByTestId("food-row").first().waitFor();
    },
    alt: "The Food Editor page, listing the foods saved on this instance. A search box, a Favorites filter and a sort control sit across the top, with chips underneath for filtering by category and by glycaemic index, and then one row per food showing its name, its carbs and the portion those carbs are for.",
    anchors: {
      search: '[data-testid="food-search"]',
      favorites: '[data-testid="food-favorites-filter"]',
      sort: '[data-testid="food-sort"]',
    },
  },
  {
    id: "food-composer",
    route: "/food",
    scenario: "patient",
    // Opened with its extra fields showing, because the collapsed form is four boxes and the
    // docs page it sits under is a table of every field a food holds.
    prepare: async (page) => {
      await openWith(
        page.getByRole("button", { name: "Add food" }),
        page.getByTestId("food-composer-details")
      );
      await page.getByTestId("food-composer-details").click();
      await page.getByLabel("Energy").waitFor();
    },
    clip: '[data-testid="food-composer"]',
    alt: "The Add food form, expanded. The top row takes the name, the carbs, the portion those carbs are for, the unit that portion is measured in, and whether the food is low, medium or high GI. Underneath it, a second row adds fat, protein, energy in kilocalories, and a category and subcategory to group the food under.",
  },
  {
    id: "meals-list",
    route: "/meals",
    scenario: "patient",
    alt: "The Meals page. A toolbar across the top holds the date range, a search box, a filter by food and an unattributed only filter. Under it the meals are grouped by day, newest first, with each row giving the time, the meal name, the carbs and the insulin given for it.",
  },
  {
    id: "connections-list",
    route: "/settings/connectors",
    scenario: "patient",
    alt: "The Connectors and Apps page. Each app, API token and connector that sends data to this site is one row, with its name, its status and how many records it sent in the last 30 days.",
  },
  {
    id: "deduplication-card",
    route: "/settings/data-quality",
    scenario: "patient",
    clip: '[data-testid="deduplicate-records"]',
    alt: "The Deduplicate Records tool, under Data Maintenance on the Data Quality settings page. It explains that it links records from different data sources that describe the same event, and offers a Run Deduplication button.",
  },
  {
    id: "alerts-configuration",
    route: "/alerts",
    alt: "The Alerts page. Three tiles across the top count how many rules are switched on, how many alerts are sounding right now, and how many fired this week. Below them sits the list of rules: an urgent low, a low, a high, and one for the sensor going quiet, each showing the reading it watches for, a switch to turn it off, and a button to send a test alert. A New alert button sits in the top corner.",
  },
  {
    id: "report-agp",
    route: "/reports/agp",
    scenario: "patient",
    alt: "The Ambulatory Glucose Profile report. It stacks every day of the chosen date range onto one 24-hour graph, drawing a middle line with shaded bands around it, and lists the share of time spent in each glucose range beside it.",
  },
  // The report pages below are photographed as the screen a reader lands on. Their figures come
  // from the seeded data, so every one of them moves a little on each capture.
  {
    id: "report-readings",
    route: "/reports/readings",
    scenario: "patient",
    alt: "The Readings report for the last 7 days. One long chart plots every glucose reading as a dot, with markers for boluses and carb entries and tracks for basal, insulin on board and carbs on board underneath. A smaller chart of the whole period sits under it for zooming in.",
  },
  {
    id: "report-treatments",
    route: "/reports/treatments",
    scenario: "patient",
    alt: "The Treatment Log for the last 7 days. A strip across the top gives the number of records, the total bolus insulin and the total carbs. Tiles under it filter by type: insulin, carbs, BG checks, notes and device events. The table below lists each record with its time, type and amounts.",
  },
  {
    id: "report-week-to-week",
    route: "/reports/week-to-week",
    scenario: "patient",
    alt: "The Week to Week report. Seven coloured lines, one for each day of the week, are drawn on one 24-hour chart of glucose, with arrows above it to move back or forward a week.",
  },
  {
    id: "report-year-overview",
    route: "/reports/year-overview",
    scenario: "patient",
    alt: "The Year Overview report. A calendar of the year has one small square for each day, coloured by that day's average glucose, with a menu above it to colour the days by another figure and a colour scale beside the menu.",
  },
  {
    id: "report-site-change-impact",
    route: "/reports/site-change-impact",
    scenario: "patient",
    alt: "The Site Change Impact report. A chart lays the glucose around every site change on top of each other, from 12 hours before the change to 24 hours after it, as a middle line with shaded bands. Figures under it compare the average glucose and the time in range before and after the change.",
  },
  {
    id: "report-sleep",
    route: "/reports/sleep",
    scenario: "patient",
    alt: "The Sleep and Overnight report. Two strips of figures across the top give the average sleep, the nights tracked, the sleep score and heart rate variability, then the overnight time in range, the dawn rise and the overnight lows. Charts of each night's sleep and glucose follow.",
  },
  {
    id: "report-steps",
    route: "/reports/steps",
    scenario: "patient",
    alt: "The Step Count report. Figures across the top give the total steps, the daily average and the length of the period. Under them, the actogram has one row for each day, with bars for the steps and a line of glucose readings on the same row.",
  },
  {
    id: "custom-report-starters",
    route: "/reports/custom/new",
    scenario: "patient",
    // The whole list is several screens tall; the top of the page shows how it is laid out.
    prepare: async (page) => {
      await page.getByTestId("report-starters").waitFor();
    },
    alt: "The New custom report page. Under the heading Start with a question, the questions are in groups, starting with Glucose and then Lows and highs. Each question has a line under it that tells what its chart shows, and an arrow to open it.",
  },
  {
    id: "custom-report-workspace",
    route: "/reports/custom/new",
    scenario: "patient",
    prepare: async (page) => {
      await openWith(page.getByText("Is there a dawn rise?"), page.getByTestId("chart-preview"));
    },
    alt: "A custom report started from the question Is there a dawn rise?. Above the chart, one sentence says what it shows. The chart draws glucose over a typical day as a middle line with shaded bands for the 10 to 90 and 25 to 75 percent ranges, over the target range. At the side, the list On this chart names its three signals, with Add a signal under them, then the settings for grouping the days.",
    anchors: {
      caption: '[data-testid="chart-caption"]',
      signals: '[data-testid="signal-rail"]',
    },
  },
  {
    id: "loop-analysis-filter-bar",
    route: "/reports/loop-analysis/daily-profile?days=7",
    scenario: "patient",
    // The Loop Analysis filters sit under the date range in the reports Filters panel, below
    // the fold of its own scroll area. The panel opens from the report actions menu.
    prepare: async (page) => {
      await page.getByRole("button", { name: "Report actions" }).click();
      await page.getByRole("menuitem", { name: "Filters", exact: true }).click();
      const filters = page.getByTestId("loop-analysis-filters");
      await filters.waitFor();
      await filters.scrollIntoViewIfNeeded();
    },
    clip: '[data-testid="loop-analysis-filters"]',
    alt: "The Loop Analysis filters, under the date range in the reports Filters panel. They hold a choice of period to compare with, a profile picker, buttons for the days of the week to include, and tick boxes that leave out the time of overrides, temporary targets, exercise, illness and time not in closed loop.",
  },
  {
    id: "loop-analysis-daily-profile",
    route: "/reports/loop-analysis/daily-profile?days=7",
    scenario: "patient",
    clip: '[data-testid="loop-analysis-daily-totals"]',
    // Seeded data: the figures move every capture.
    alt: "The row of tiles at the top of the Daily profile page. The tiles show the days with data, the total insulin each day, the basal and bolus split, automatic and manual boluses, delivered and scheduled basal, and the net loop correction each day. A link under the tiles opens the Insulin Delivery report.",
  },
  {
    id: "loop-analysis-daily-glucose",
    route: "/reports/loop-analysis/daily-profile?days=7",
    scenario: "patient",
    prepare: (page) =>
      showOnly(page, '[data-testid="loop-analysis-daily-curves"]', [
        ':has(> [data-testid="loop-analysis-panel-glucose"])',
        '[data-testid="loop-analysis-panel-carbs"]',
      ]),
    clip: '[data-testid="loop-analysis-daily-curves"]',
    // Seeded data: the figures move every capture.
    alt: "The glucose chart of the Daily profile page, with the carbs chart under it. The carbs chart is the last chart on the page. Its axis shows the time of day for all the charts. On the glucose chart, a line shows the median glucose at each time of day. Two shaded bands around the line show the middle half and most of the readings. The target range is behind them. A key under the glucose chart gives the name of each band.",
  },
  {
    id: "loop-analysis-net-correction",
    route: "/reports/loop-analysis/daily-profile?days=7",
    scenario: "patient",
    prepare: (page) =>
      showOnly(page, '[data-testid="loop-analysis-daily-curves"]', [
        '[data-testid="loop-analysis-net-correction"]',
        '[data-testid="loop-analysis-panel-carbs"]',
      ]),
    clip: '[data-testid="loop-analysis-daily-curves"]',
    // Seeded data: the figures move every capture.
    alt: "The net loop correction chart of the Daily profile page, with the carbs chart under it. The carbs chart is the last chart on the page. Its axis shows the time of day for all the charts. A line shows the mean insulin that the loop added or removed at each time of day, above or below zero. A band shows the middle half of the temp basal change. Under the net loop correction chart, switches add manual temps, suspends and inferred delivery as separate lines.",
  },
  {
    id: "loop-analysis-meals-events",
    route: "/reports/loop-analysis/meals-and-events?days=7",
    scenario: "patient",
    clip: '[data-testid="loop-analysis-event-builder"]',
    alt: "The Events to align box on the Meals and events page. Each row is one kind of event. A row has a kind of event, here meals, a start time and an end time of day, and a range of grams for meals. Under the rows are the time to show before and after each event, and a tick box for isolated events only.",
  },
  {
    id: "loop-analysis-event-glucose-change",
    route: "/reports/loop-analysis/meals-and-events?days=7",
    scenario: "patient",
    prepare: async (page) => {
      await showOnly(page, '[data-testid="loop-analysis-event-response"]', [
        "ul",
        '[data-testid="loop-analysis-event-window"]',
        '[data-testid="loop-analysis-event-curves"]',
      ]);
      await showOnly(page, '[data-testid="loop-analysis-event-curves"]', [
        '[data-testid="loop-analysis-panel-glucose-change"]',
        '[data-testid="loop-analysis-panel-cob"]',
        "p",
      ]);
    },
    clip: '[data-testid="loop-analysis-event-response"]',
    // Seeded data: the figures move every capture.
    alt: "The change in glucose chart of the Meals and events page, with the carbs on board chart under it. The carbs on board chart is the last chart on the page. Its axis shows the hours before and after the event for all the charts. Above the charts, a key gives the colour of the meals and the number of meals. All meals are aligned at zero, the time of the meal. A line shows the median change in glucose from the start, with shaded bands for the spread, from one hour before to five hours after. A note under the charts gives the meaning of the bands.",
  },
  {
    id: "loop-analysis-event-metrics",
    route: "/reports/loop-analysis/meals-and-events?days=14&anchor1=Meal&anchor2=CorrectionBolus",
    scenario: "patient",
    clip: '[data-testid="loop-analysis-event-metrics-table"]',
    // Seeded data: the figures move every capture.
    alt: "The table of what happened after each event, with one column for meals and one column for correction boluses. Each cell shows the median and the middle half. The meals column shows the rise figures. The corrections column shows the fall figures: the drop to the window end, the lowest glucose, the time to the lowest glucose, the drop for each unit above schedule, and how many events went below range.",
  },
  {
    id: "loop-analysis-predictions",
    route: "/reports/loop-analysis/prediction-accuracy?days=7",
    scenario: "patient",
    clip: '[data-testid="loop-analysis-prediction-error"]',
    // Seeded data: the figures move every capture.
    alt: "The Error by horizon chart of the Prediction accuracy page. There is one chart for each prediction curve of the loop. Each chart shows the spread of the prediction minus the reading at 30, 60, 90 and 120 minutes ahead. A bold line shows the bias. The MAE and the number of predictions are above each horizon.",
  },
  {
    id: "loop-analysis-prediction-detail",
    route: "/reports/loop-analysis/prediction-accuracy?days=7",
    scenario: "patient",
    clip: '[data-testid="loop-analysis-prediction-detail"]',
    // Seeded data: the figures move every capture.
    alt: "The By hour and context box of the Prediction accuracy page. If there is more than one curve, buttons at the top select one. A heat map shows the bias of that curve at each hour of the day. A table under it shows the bias, the MAE and the number of predictions in each context, for example after a meal or fasting.",
  },
  {
    id: "loop-analysis-loop-health",
    route: "/reports/loop-analysis/loop-health?days=7",
    scenario: "patient",
    clip: '[data-testid="loop-analysis-health-strips"]',
    // Seeded data: the figures move every capture.
    alt: "The hourly charts of the Loop health page. Bar charts show the share of each hour of the day with the loop closed, the CGM active and the pump active. More bar charts show the algorithm zero temps and the time at max basal by hour. The last chart shows the sensitivity ratio of the loop by hour, with a line at 1.0.",
  },
  {
    id: "loop-analysis-settings-evidence",
    route: "/reports/loop-analysis/settings-evidence?days=30",
    scenario: "patient",
    clip: '[data-testid="loop-analysis-settings-evidence-isf"]',
    // Seeded data: the figures move every capture.
    alt: "The insulin sensitivity (ISF) box of the Settings evidence page. A chart shows the ISF of the profile as a line. Each block of the day with enough episodes has a dot for the observed figure, with its spread. A hollow dot is a figure with low confidence. Under the chart is one row for each block, with the figure, the number of episodes and the confidence.",
  },
  {
    id: "loop-analysis-recurring-events",
    route: "/reports/loop-analysis/recurring-events?days=30",
    scenario: "patient",
    clip: '[data-testid="recurring-event-card"]',
    // Seeded data: the counts and events move every capture, and the first card found is not always the same rule.
    alt: "The first card of the Recurring events page. It shows the name of the event, how many times it occurred and the number for each week. Lines under the name tell when the events occurred most, or their cause. A bar chart shows the events at each hour of the day. Under the chart is a list of the most recent events, with the date, the time and the values of each.",
  },
  {
    id: "sharing-settings",
    route: "/settings/members",
    scenario: "patient",
    alt: "The top of the Sharing and Privacy settings page. The Public access card fills the screen: a switch for whether anyone with the link can view your data, a tile for each kind of data, and a choice of how far back. Invites, guest links and your list of members follow further down the page.",
  },
  {
    id: "settings-overview",
    route: "/settings",
    scenario: "patient",
    alt: "The main Settings page, a grid of cards linking to each group of settings: your account, your data sources, sharing, alerts, appearance and more.",
  },
  {
    id: "sharing-public-link",
    route: "/settings/members",
    scenario: "patient",
    arrange: openPublicShare,
    prepare: settledPublicLink,
    clip: '[data-testid="public-access-card"]',
    alt: "The Public access card, switched on. The address is hidden behind dots, with buttons to show it, copy it, and regenerate it beside them, then a tile for each kind of data you can share or keep back, a choice between all history and the last 24 hours, and a sentence spelling out what a viewer would see.",
    anchors: {
      enable: '[data-testid="public-access-toggle"]',
      "time-window": '[data-testid="public-access-window"]',
    },
  },
  {
    id: "sharing-public-link-new",
    route: "/settings/members",
    scenario: "patient",
    arrange: openNewPublicLink,
    prepare: settledPublicLink,
    clip: '[data-testid="public-access-card"]',
    alt: "The Public access card just after it is switched on. The address is hidden behind dots, with buttons to show it, copy it, and regenerate it. Blood glucose is the only kind of data that is shared, and the time window is the last 24 hours.",
  },
  {
    id: "sharing-invite-card",
    route: "/settings/members",
    scenario: "patient",
    prepare: async (page) => {
      await openWith(
        page.getByRole("button", { name: "Create Invite Link" }),
        page.getByTestId("create-invite-card")
      );
    },
    clip: '[data-testid="create-invite-card"]',
    alt: "The Create Invite Link card. You can name the invite, tick the roles the person should have, choose how long the link stays usable, and limit them to the last 24 hours of data before pressing Create Link.",
  },
  {
    id: "sharing-guest-links",
    route: "/settings/members",
    scenario: "patient",
    arrange: inviteAGuest,
    clip: '[data-testid="guest-links"]',
    alt: "The Temporary Guest Links section, with one link made for a school nurse. It is marked Pending because nobody has used the code yet, and shows when it was created, when it expires, and a Revoke button.",
  },
  {
    id: "guest-code-entry",
    route: "/guest",
    scenario: "first-run",
    session: "anonymous",
    clip: '[data-testid="guest-code-card"]',
    alt: "The guest code page. Someone you have sent a code to types it into a single box and presses Access Data; the page explains the code works once and keeps that device signed in for 48 hours.",
  },
  {
    id: "clock-list",
    route: "/clock",
    scenario: "patient",
    arrange: aSecondClockFace,
    alt: "The Clock page, listing the clocks saved on this instance: one called Bedside Clock and one called Kitchen display. Each is a card with a small live copy of the face on top, then the date it was last changed and buttons to edit it or open it full screen. A New clock button sits in the page header.",
  },
  {
    id: "clock-example",
    route: "/clock/{clockId}",
    scenario: "patient",
    session: "anonymous",
    // The face sizes itself to the screen, so a desktop frame leaves the reading a speck in a
    // field of black; a phone is both the honest device for it and a legible picture. Clipped
    // to the face's own rows because even a phone frame is mostly the empty screen around it,
    // which at docs-column width shrinks the reading past legibility.
    viewport: "mobile",
    clip: '[data-testid="clock-face-rows"]',
    arrange: seededClockFace,
    // The reading and its trend come from the seeded data, so this one image differs every capture.
    alt: "A clock face as it looks on a phone or tablet left by the bed: the latest glucose reading in large digits, an arrow for which way it is heading, and the change since the reading before it underneath.",
  },
  {
    id: "clock-builder",
    route: "/clock/config/{clockId}",
    scenario: "patient",
    arrange: seededClockFace,
    alt: "The clock editor. The face fills the canvas showing the reading it will display, with a plus button above and below it for adding another row of information, and a toolbar across the top to undo, save and preview.",
  },
  {
    id: "sign-in",
    route: "/auth/login",
    scenario: "first-run",
    session: "anonymous",
    clip: '[data-testid="sign-in-card"]',
    alt: "The Nocturne sign-in card. Sign in with passkey is the main button, with a username option and a recovery code link under it, and a Request membership link at the bottom for someone who has not been given access yet.",
    anchors: {
      passkey: '[data-testid="passkey-sign-in"]',
      "request-membership": '[data-testid="request-membership-link"]',
    },
  },
  {
    id: "oauth-consent",
    route:
      "/oauth/consent?client_id={clientId}&redirect_uri=com.example.glucotracker%3A%2Foauth%2Fcallback&scope=glucose.read%20treatments.read&state=docs&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256",
    scenario: "patient",
    arrange: registerGuideApp,
    clip: '[data-testid="oauth-consent-card"]',
    alt: "The consent screen Nocturne shows when an app asks for access. GlucoTracker wants to access your Nocturne data. A warning says the app is not in the known app directory, a line gives the address that approving sends access to, and a list gives what the app asks to do: view glucose readings and view treatments. A note says the app cannot delete your data. A box offers to share only the last 24 hours of data, and Deny and Approve buttons are at the bottom.",
  },
  {
    id: "request-membership-dialog",
    route: "/auth/login",
    scenario: "first-run",
    session: "anonymous",
    prepare: async (page) => {
      await page.getByTestId("request-membership-link").click();
      await page.getByTestId("request-membership-dialog").waitFor();
    },
    clip: '[data-testid="request-membership-dialog"]',
    alt: "The Request Membership box. You type your name and a short note to the site owner, up to 500 characters, then press Send request and make a passkey.",
  },
  {
    id: "totp-setup",
    route: "/settings/account",
    scenario: "patient",
    prepare: async (page) => {
      await page.getByRole("button", { name: "Add authenticator" }).click();
      await page.getByTestId("totp-setup-dialog").waitFor();
    },
    clip: '[data-testid="totp-setup-dialog"]',
    // The QR code and the secret are minted per run, so this one image differs every capture.
    alt: "The Set up authenticator app box. It shows a QR code to scan with an authenticator app, the same secret written out for typing in by hand, a place to name the app, and six boxes for the code it gives back.",
  },
  {
    id: "totp-challenge",
    route: "/auth/login",
    scenario: "first-run",
    // Its prepare signs a browser in. On the shared anonymous context that session would
    // outlive the entry and every later anonymous capture would be photographing a signed-in
    // browser instead of a stranger's.
    session: "isolated",
    arrange: enrolAuthenticator,
    prepare: signInToTheAuthenticatorStep,
    clip: '[data-testid="sign-in-card"]',
    alt: "The second step of signing in on an account that uses an authenticator app. After the passkey, Nocturne asks for the current six-digit code from the authenticator app before it will finish signing you in.",
  },
  // The alert entries come last, and among them the ones that create rules follow the ones that
  // read the seeded set: an arranged rule would otherwise join the alerts list, the simulator's
  // replay and the lookup of the seeded Low by name. The tracker entries arrange rules of their own
  // (a tracker's thresholds), so they sit with those. Do not disturb is last of all because it
  // silences every alert after it.
  {
    id: "alert-rule-editor",
    route: "/alerts/{ruleId}",
    scenario: "patient",
    arrange: seededLowRule,
    // The historic firings are the seeded alarm history, so this one image differs every capture.
    alt: "The page for editing one alert rule, here the Low rule. The main column starts with a Name and severity card for its name, description and how serious it is, then a Condition card that reads Notify when all of these are true, with one line saying glucose below 70. Down the right side, a Check the alert panel says how many times the rule would have gone off in the last 14 days and offers Send a test alert and Replay a past day, and under it a list of the times this rule has actually gone off.",
  },
  {
    id: "alert-rule-identity",
    route: "/alerts/{ruleId}",
    scenario: "patient",
    arrange: seededLowRule,
    clip: '[data-testid="alert-identity-card"]',
    alt: "The Name and severity card of an alert rule. It holds boxes for the name of the rule and an optional description, a Severity menu set to Warning, an Enabled switch in the top corner, and a tick box for Also alert during Do Not Disturb.",
    anchors: {
      severity: '[data-testid="alert-severity"]',
      "allow-dnd": '[data-testid="alert-allow-dnd"]',
      enabled: '[data-testid="alert-enabled"]',
    },
  },
  {
    id: "alert-rule-add-picker",
    route: "/alerts/{ruleId}",
    scenario: "patient",
    arrange: seededLowRule,
    prepare: async (page) => {
      await page.getByTestId("alert-condition-card").getByTestId("alert-add-condition").click();
      await page.getByTestId("alert-add-picker").waitFor();
    },
    clip: '[data-testid="alert-add-picker"]',
    alt: "The list that opens from Add condition, grouped under headings. The top of it shows the glucose conditions: Glucose, Glucose bucket, Predicted glucose, Rate of change, Trend and Sensor stale, each with a coloured icon and a line saying what it checks, with the insulin group starting below.",
  },
  {
    id: "alerts-history",
    route: "/alerts/history",
    scenario: "patient",
    // Every row is the seeded alarm history, so this one image differs every capture.
    alt: "The Alert history page. Under Recent fires, each row names the rule that went off with a coloured dot and a label for how serious it was, marks the ones someone acknowledged, and gives when the alert started and ended and how long it lasted.",
  },
  {
    id: "alerts-simulator",
    route: "/alerts/simulator",
    scenario: "patient",
    prepare: replayPlayedThrough,
    // The replay covers the last 24 hours of seeded readings, so this one image differs every
    // capture.
    alt: "The Simulator page after a replay of the last 24 hours. A glucose graph fills the top with a marker wherever an alert would have gone off, a playback strip under it shows each event as a tick, a list names every alert and the time it would have fired, and a panel beside them lists your rules.",
  },
  {
    id: "alert-rule-sustained-low",
    route: "/alerts/{ruleId}",
    scenario: "patient",
    arrange: lowOvernight,
    clip: '[data-testid="alert-condition-card"]',
    alt: "The Condition card of a rule called Low overnight. It reads Notify when all of these are true, then two lines: glucose below 70 for at least 20 minutes, and a time of day from 10:00 PM to 07:00 AM in the time zone on the patient record.",
    anchors: {
      operator: '[data-testid="alert-condition-card"] [data-testid="alert-operator-toggle"]',
      sustained: '[data-testid="alert-condition-card"] [data-testid="alert-sustained-minutes"]',
    },
  },
  {
    id: "alert-rule-nested-group",
    route: "/alerts/{ruleId}",
    scenario: "patient",
    arrange: fallingTowardLow,
    clip: '[data-testid="alert-condition-card"]',
    alt: "The Condition card of a rule called Falling toward low. It reads Notify when any of these are true, then a line for glucose below 70, then an indented group box matching all of two lines inside it: glucose below 100, and a rate of change falling at least 2 mg/dL a minute.",
    anchors: {
      group: '[data-testid="alert-condition-card"] [data-testid="alert-condition-group"]',
    },
  },
  {
    id: "alert-rule-row-actions",
    route: "/alerts/{ruleId}",
    scenario: "patient",
    arrange: fallingTowardLow,
    // The card sits low on the page, where the menu has no room below the row and opens upwards,
    // out of the clip. Centred it opens downwards, over the card, and clear of the sticky banner
    // that would cover a card scrolled to the very top.
    prepare: async (page) => {
      const card = page.getByTestId("alert-condition-card");
      await card.evaluate((el) => el.scrollIntoView({ block: "center" }));
      await card.getByTestId("alert-row-actions").first().click();
      await page.getByTestId("alert-row-actions-menu").waitFor();
    },
    clip: '[data-testid="alert-condition-card"]',
    alt: "The actions menu opened from the three-dot button at the end of a condition line. It offers Add “for at least”, Make it the opposite (NOT), Put in an “all of” group, Put in an “any of” group, Move up, Move down, and Remove.",
  },
  {
    id: "alert-rule-channels",
    route: "/alerts/{ruleId}",
    scenario: "patient",
    arrange: lowOvernight,
    clip: '[data-testid="alert-channels-card"]',
    alt: "The Channels card of an alert rule, listing where the alert is sent. An In-app entry shows the member it is sent to, a Webhook entry shows its web address, and an Add channel button sits underneath.",
  },
  {
    id: "alert-rule-auto-resolve",
    route: "/alerts/{ruleId}",
    scenario: "patient",
    arrange: highThatClearsItself,
    clip: '[data-testid="alert-auto-resolve-card"]',
    alt: "The Auto-resolve card switched on, with a Suggest button beside the switch. Its condition reads Notify when all of these are true, with one line: rate of change falling at least 1 mg/dL a minute, for at least 15 minutes.",
  },
  {
    id: "alert-rule-smart-snooze",
    route: "/alerts/{ruleId}",
    scenario: "patient",
    arrange: lowWithSmartSnooze,
    clip: '[data-testid="alert-smart-snooze-card"]',
    alt: "The Smart snooze card switched on. It extends a snooze by 15 minutes at a time while its condition holds, here glucose trending upward, and explains which alerts are extended when no condition is set.",
  },
  {
    id: "trackers-active",
    route: "/trackers",
    scenario: "patient",
    clip: '[data-testid="active-trackers"]',
    // Ages and start times come from the seeded device-change schedule, so this image differs every capture.
    alt: "The Active tab of the trackers page. Each running tracker is a row: a CGM sensor, an infusion site, an insulin reservoir and a pump battery, each with the time left before it is due in large type, how old it is and when it was started. Every row has a Complete button and a delete button, the reservoir row also has Record Level, and a Start Tracker menu sits in the top corner.",
  },
  {
    id: "tracker-pill-bar",
    route: "/",
    scenario: "patient",
    // The bar lays its pills straight into this row (display: contents), so the row is the clip.
    clip: '[data-testid="status-pills"]',
    anchors: { trackers: '[data-testid="status-pills"] [data-testid="tracker-pill-bar"] button' },
    // Ages and the loop's figures come from the seeded data, so this image differs every capture.
    alt: "The row of status pills beside the current reading on the home screen. After the pills your pump and loop report comes one pill per running tracker, each giving its name and how long it has been running, with a thin line underneath showing how much of its expected life is used up.",
  },
  {
    id: "tracker-pill-popover",
    route: "/",
    scenario: "patient",
    prepare: async (page) => {
      await openWith(
        page
          .getByTestId("status-pills")
          .getByTestId("tracker-pill-bar")
          .getByRole("button")
          .first(),
        page.getByTestId("tracker-pill-popover")
      );
    },
    clip: '[data-testid="tracker-pill-popover"]',
    // Running time, time remaining and the start time come from the seeded schedule, so this image differs every capture.
    alt: "The panel that opens when you tap a tracker pill. It shows how long the tracker has been running, its expected lifespan, the time remaining and when it was started, with a Complete Tracker button at the bottom.",
  },
  {
    id: "tracker-editor",
    route: "/trackers",
    scenario: "patient",
    arrange: sensorTrackerWithThresholds,
    prepare: openThresholdTrackerEditor,
    clip: '[data-testid="tracker-editor"]',
    alt: "The Edit Definition box for a tracker. It asks for a name and a category, an optional description, whether the tracker runs for a length of time or is booked for a date, and the expected lifespan, here 240 hours. Under that is the list of device events that restart the tracker automatically, with Sensor Start ticked.",
  },
  {
    id: "tracker-triggers",
    route: "/trackers",
    scenario: "patient",
    arrange: sensorTrackerWithThresholds,
    prepare: (page) => centreInTrackerEditor(page, "tracker-triggers"),
    clip: '[data-testid="tracker-triggers"]',
    alt: "The Restart automatically on section of the tracker editor. It lists the device events a tracker can restart on, from Sensor Start to Pump Battery Change, each with a tick box; Sensor Start is ticked. Under the list is an optional box for words the event notes must contain.",
  },
  {
    id: "tracker-thresholds",
    route: "/trackers",
    scenario: "patient",
    arrange: sensorTrackerWithThresholds,
    // Three steps are taller than the editor's 90% of a desktop-high window.
    viewport: "desktop-tall",
    prepare: (page) => centreInTrackerEditor(page, "tracker-thresholds"),
    clip: '[data-testid="tracker-thresholds"]',
    alt: "The Notification thresholds list inside the tracker editor, with three steps: an Info notice 1 day before the sensor ends, a Warning 2 hours before it ends, and an Urgent alert 10 days after it starts. Each step has a level, a time made of a number, a unit and before it ends or after it starts, a Channels button for choosing where it is delivered, and a message.",
  },
  {
    id: "tracker-complete-dialog",
    route: "/trackers",
    scenario: "patient",
    prepare: async (page) => {
      await openWith(
        page.getByTestId("tracker-complete").first(),
        page.getByTestId("tracker-completion-dialog")
      );
    },
    clip: '[data-testid="tracker-completion-dialog"]',
    // The completion time defaults to now, so this image differs every capture.
    alt: "The Complete box for a tracker. It asks when the change happened, the reason it ended, and optional notes, with a tick box to start a fresh one straight away.",
  },
  {
    id: "alerts-dnd",
    route: "/alerts/dnd",
    scenario: "patient",
    arrange: quietHours,
    alt: "The Do not disturb page. The Manual card has its switch on, with an optional box for when it should switch itself off. The Schedule card has quiet hours switched on from 10:00 PM to 07:00 AM, with a note that the times follow the time zone on your patient record.",
  },
  // Last, because the connector stays on in the tenant that the entries share.
  {
    id: "connector-dexcom-enabled",
    route: "/settings/connectors/dexcom",
    scenario: "patient",
    arrange: async ({ fetch }) => {
      await fetch("/api/v4/connectors/config/dexcom/active", {
        method: "PATCH",
        body: { isActive: true },
      });
      return {};
    },
    prepare: async (page) => {
      await page
        .locator('[data-testid="connector-enable"] [role="switch"][data-state="checked"]')
        .waitFor();
    },
    clip: '[data-testid="connector-enable"]',
    alt: "The Enable connector card of the Dexcom connection page, with its switch on.",
  },
];
