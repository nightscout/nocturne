import {
  OAuthClient,
  OAuthErrorCode,
  OAuthScope,
  OAuthTokenGrantType,
  OAuthTokenTypeHint,
} from "@nocturne/api-client";
import { serverError } from "./api-errors";
import { isRecord } from "./guards";
import { BROWSER_NAME, TARGET } from "./target";

/**
 * What the extension asks the server for. `device.notify` lets it acknowledge an alert, or run an
 * alert notification's action, without `alerts.readwrite`; the server decides from the person's
 * membership whether that acknowledges for everyone or mutes the alert for them only.
 */
export const SCOPES: readonly OAuthScope[] = [
  OAuthScope.GlucoseRead,
  OAuthScope.TreatmentsRead,
  OAuthScope.AlertsRead,
  OAuthScope.DeviceNotify,
];

const CLIENT_NAME = `Nocturne for ${BROWSER_NAME}`;
/** The site's directory of known apps names each build by this (KnownOAuthClients). */
const SOFTWARE_ID = `com.nocturne.extension.${TARGET}`;
const CLIENT_URI = "https://github.com/nightscout/nocturne";

/** Refresh this long before the access token expires. */
const REFRESH_SKEW_MS = 60_000;

/**
 * How long a refresh may take, and how long a caller waits for one under way. Chrome stops a
 * service worker whose fetch gets no answer in 30 s, so it is below that. A refresh that is aborted
 * may still have rotated the token on the server, which redeems the old one again as long as the
 * replacement was never used, so the next refresh recovers.
 */
export const REFRESH_TIMEOUT_MS = 20_000;

const LINK_KEY = "link";

/** The credential for the linked server, kept in `chrome.storage.local`. */
export interface Link {
  /** The server's origin, with no trailing slash. */
  server: string;
  clientId: string;
  accessToken: string;
  refreshToken: string;
  /** Unix milliseconds. */
  expiresAt: number;
  /** Unix milliseconds. Notifications created before it are not raised. */
  linkedAt: number;
  /** The server refused the refresh token, so only linking again gives a credential. */
  needsRelink?: boolean;
}

/** There is no usable credential: never linked, unlinked, or the refresh token was refused. */
export class NotLinkedError extends Error {
  constructor(message = "The extension is not connected to a Nocturne site.") {
    super(message);
    this.name = "NotLinkedError";
  }
}

function isLink(value: unknown): value is Link {
  return (
    isRecord(value) &&
    typeof value.server === "string" &&
    typeof value.clientId === "string" &&
    typeof value.accessToken === "string" &&
    typeof value.refreshToken === "string" &&
    typeof value.expiresAt === "number" &&
    typeof value.linkedAt === "number"
  );
}

function linkOrNull(value: unknown): Link | null {
  return isLink(value) ? value : null;
}

export async function readLink(): Promise<Link | null> {
  const stored = await chrome.storage.local.get<{ [LINK_KEY]?: unknown }>(LINK_KEY);
  return linkOrNull(stored[LINK_KEY]);
}

/**
 * Holds every change of the stored link, so one that depends on what is stored reads and writes as
 * one step.
 */
function changingLink<T>(change: () => Promise<T>): Promise<T> {
  return navigator.locks.request("nocturne-link", change);
}

async function writeLink(link: Link): Promise<void> {
  await changingLink(() => chrome.storage.local.set({ [LINK_KEY]: link }));
}

/** Stores the link's new state, unless the person disconnected it or connected again meanwhile. */
function updateLink(link: Link): Promise<boolean> {
  return changingLink(async () => {
    if (!sameConnection(await readLink(), link)) return false;
    await chrome.storage.local.set({ [LINK_KEY]: link });
    return true;
  });
}

/**
 * Calls `listener` whenever the link is written or removed, in any of the extension's contexts. A
 * token refresh writes it too; `sameConnection` tells that apart from a new link.
 */
export function onLinkChanged(
  listener: (link: Link | null, previous: Link | null) => void
): () => void {
  const handler = (changes: Record<string, chrome.storage.StorageChange>, area: string) => {
    if (area !== "local" || !(LINK_KEY in changes)) return;
    const change = changes[LINK_KEY];
    listener(linkOrNull(change.newValue), linkOrNull(change.oldValue));
  };
  chrome.storage.onChanged.addListener(handler);
  return () => chrome.storage.onChanged.removeListener(handler);
}

/** Whether two links are the same connection of the same person, one maybe with fresher tokens. */
export function sameConnection(a: Link | null, b: Link | null): boolean {
  return (
    !!a && !!b && a.server === b.server && a.clientId === b.clientId && a.linkedAt === b.linkedAt
  );
}

/**
 * The origin of what the person typed: `nocturne.example.com` becomes
 * `https://nocturne.example.com`. Null when it is not a web address.
 */
export function serverOrigin(input: string): string | null {
  const trimmed = input.trim();
  if (!trimmed) return null;
  try {
    const url = new URL(/^[a-z][a-z\d+.-]*:\/\//i.test(trimmed) ? trimmed : `https://${trimmed}`);
    return url.protocol === "https:" || url.protocol === "http:" ? url.origin : null;
  } catch {
    return null;
  }
}

/**
 * The match pattern `chrome.permissions` takes for a server. Firefox match patterns hold no port,
 * and grant one that names a port without matching any request, so the pattern covers the server's
 * host on every port.
 */
export function originPattern(server: string): string {
  const url = new URL(server);
  return `${url.protocol}//${url.hostname}/*`;
}

/** `fetch` for the generated clients, with no cookies, so only the bearer token authenticates. */
export function plainHttp(token?: string) {
  return {
    fetch(url: RequestInfo, init?: RequestInit): Promise<Response> {
      const headers = new Headers(init?.headers);
      if (token) headers.set("Authorization", `Bearer ${token}`);
      return fetch(url, { ...init, headers, credentials: "omit" });
    },
  };
}

/**
 * An OAuthError as sent: a newer server may answer with a code this build has no OAuthErrorCode
 * for.
 */
interface OAuthRefusal {
  error: string;
  error_description?: string;
}

function oauthError(error: unknown): OAuthRefusal | null {
  const body = serverError(error)?.body;
  if (!body || typeof body.error !== "string") return null;
  return {
    error: body.error,
    error_description:
      typeof body.error_description === "string" ? body.error_description : undefined,
  };
}

function describeOAuth(error: OAuthRefusal): string {
  return error.error_description ? `${error.error}: ${error.error_description}` : error.error;
}

/**
 * Only the defined fields: the generated client writes every key, so `undefined` would be sent as
 * text.
 */
function form(fields: Record<string, string | undefined>): Record<string, string> {
  const defined: Record<string, string> = {};
  for (const [key, value] of Object.entries(fields)) {
    if (value !== undefined) defined[key] = value;
  }
  return defined;
}

export interface DeviceFlow {
  userCode: string;
  verificationUri: string;
  /** The verification page with the code filled in, when the server gives one. */
  verificationUriComplete: string | null;
  /** Unix milliseconds. */
  expiresAt: number;
}

export interface PendingLink {
  flow: DeviceFlow;
  /** Waits for the person to approve the code, then stores the credential. */
  complete(signal: AbortSignal): Promise<Link>;
}

/**
 * The client id this browser registered on each server. Registration is rate limited per address (a
 * few an hour), so connecting again reuses the id until the server no longer knows it.
 */
const CLIENTS_KEY = "clients";

async function knownClient(server: string): Promise<string | null> {
  const { [CLIENTS_KEY]: clients } =
    await chrome.storage.local.get<Record<string, unknown>>(CLIENTS_KEY);
  const clientId = isRecord(clients) ? clients[server] : undefined;
  return typeof clientId === "string" ? clientId : null;
}

async function rememberClient(server: string, clientId: string): Promise<void> {
  const { [CLIENTS_KEY]: clients } =
    await chrome.storage.local.get<Record<string, unknown>>(CLIENTS_KEY);
  await chrome.storage.local.set({
    [CLIENTS_KEY]: { ...(isRecord(clients) ? clients : {}), [server]: clientId },
  });
}

async function register(oauth: OAuthClient, server: string): Promise<string> {
  const registration = await oauth.register({
    client_name: CLIENT_NAME,
    software_id: SOFTWARE_ID,
    software_version: chrome.runtime.getManifest().version,
    client_uri: CLIENT_URI,
    scope: SCOPES.join(" "),
    redirect_uris: [],
  });
  const clientId = registration.client_id;
  if (!clientId) throw new Error("The server did not register the extension.");
  await rememberClient(server, clientId);
  return clientId;
}

/** Registers a client on the server if needed and asks it for a device code (RFC 7591, RFC 8628). */
export async function beginLink(server: string): Promise<PendingLink> {
  const oauth = new OAuthClient(server, plainHttp());
  const authorize = (id: string) =>
    oauth.deviceAuthorization(form({ client_id: id, scope: SCOPES.join(" ") }));

  let clientId = await knownClient(server);
  let device = clientId
    ? await authorize(clientId).catch((error: unknown) => {
        if (oauthError(error)?.error === OAuthErrorCode.InvalidClient) return null;
        throw error;
      })
    : null;
  if (!clientId || !device) {
    clientId = await register(oauth, server);
    device = await authorize(clientId);
  }
  const linkedClient = clientId;

  if (!device.device_code || !device.user_code || !device.verification_uri) {
    throw new Error("The server did not give a sign-in code.");
  }

  const expiresAt = Date.now() + (device.expires_in ?? 600) * 1000;
  const deviceCode = device.device_code;
  let intervalMs = Math.max(1, device.interval ?? 5) * 1000;

  return {
    flow: {
      userCode: device.user_code,
      verificationUri: device.verification_uri,
      verificationUriComplete: device.verification_uri_complete ?? null,
      expiresAt,
    },
    async complete(signal) {
      for (;;) {
        await delay(intervalMs, signal);
        if (Date.now() >= expiresAt) throw new Error("The code expired before it was approved.");
        try {
          const token = await oauth.token(
            form({
              grant_type: OAuthTokenGrantType.DeviceCode,
              device_code: deviceCode,
              client_id: linkedClient,
            }),
            signal
          );
          const link = linkFrom(server, linkedClient, token, Date.now());
          await writeLink(link);
          return link;
        } catch (error) {
          const code = oauthError(error)?.error;
          if (code === OAuthErrorCode.AuthorizationPending) continue;
          if (code === OAuthErrorCode.SlowDown) {
            intervalMs += 5000;
            continue;
          }
          if (code === OAuthErrorCode.AccessDenied)
            throw new Error("The sign-in request was denied.", { cause: error });
          if (code === OAuthErrorCode.ExpiredToken)
            throw new Error("The code expired before it was approved.", { cause: error });
          throw error;
        }
      }
    },
  };
}

function linkFrom(
  server: string,
  clientId: string,
  token: { access_token?: string; refresh_token?: string; expires_in?: number },
  linkedAt: number,
  previousRefreshToken = ""
): Link {
  if (!token.access_token) throw new Error("The server did not give an access token.");
  return {
    server,
    clientId,
    accessToken: token.access_token,
    // The refresh token rotates; keep the old one if the server does not send a new one.
    refreshToken: token.refresh_token ?? previousRefreshToken,
    expiresAt: Date.now() + (token.expires_in ?? 3600) * 1000,
    linkedAt,
  };
}

function delay(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal.aborted) {
      reject(signal.reason);
      return;
    }
    const timer = setTimeout(resolve, ms);
    signal.addEventListener(
      "abort",
      () => {
        clearTimeout(timer);
        reject(signal.reason);
      },
      { once: true }
    );
  });
}

export function needsRefresh(link: Link, now = Date.now()): boolean {
  return now >= link.expiresAt - REFRESH_SKEW_MS;
}

/**
 * A current access token for the linked server, refreshed first when it is about to expire. Each
 * refresh replaces the refresh token, so every context of the extension refreshes under one lock
 * and reads the stored link again inside it. Rejects with a TimeoutError when the site does not
 * answer, and keeps the link.
 */
export async function accessToken(
  options: { force?: boolean } = {}
): Promise<{ server: string; token: string }> {
  const link = await readLink();
  if (!link || link.needsRelink) throw new NotLinkedError();
  if (!options.force && !needsRefresh(link))
    return { server: link.server, token: link.accessToken };

  const wait = { signal: AbortSignal.timeout(REFRESH_TIMEOUT_MS) };
  return navigator.locks.request("nocturne-token-refresh", wait, async () => {
    const current = await readLink();
    if (!current || current.needsRelink) throw new NotLinkedError();
    if (current.accessToken !== link.accessToken && !needsRefresh(current)) {
      return { server: current.server, token: current.accessToken };
    }
    if (!options.force && !needsRefresh(current))
      return { server: current.server, token: current.accessToken };
    if (!current.refreshToken) {
      await updateLink({ ...current, needsRelink: true });
      throw new NotLinkedError("The sign-in expired. Connect the site again.");
    }

    let refreshed: Link;
    try {
      const token = await new OAuthClient(current.server, plainHttp()).token(
        form({
          grant_type: OAuthTokenGrantType.RefreshToken,
          refresh_token: current.refreshToken,
          client_id: current.clientId,
        }),
        AbortSignal.timeout(REFRESH_TIMEOUT_MS)
      );
      refreshed = linkFrom(
        current.server,
        current.clientId,
        token,
        current.linkedAt,
        current.refreshToken
      );
    } catch (error) {
      const refusal = oauthError(error);
      if (refusal?.error === OAuthErrorCode.InvalidGrant) {
        await updateLink({ ...current, needsRelink: true });
        throw new NotLinkedError(
          `The site refused the sign-in (${describeOAuth(refusal)}). Connect it again.`
        );
      }
      throw error;
    }

    if (!(await updateLink(refreshed))) {
      await signOut(refreshed);
      throw new NotLinkedError();
    }
    return { server: refreshed.server, token: refreshed.accessToken };
  });
}

/** Revokes the refresh token on the server, if it can be reached. */
async function signOut(link: Link): Promise<void> {
  if (!link.refreshToken) return;
  try {
    await new OAuthClient(link.server, plainHttp()).revoke(
      form({ token: link.refreshToken, token_type_hint: OAuthTokenTypeHint.RefreshToken }),
      AbortSignal.timeout(REFRESH_TIMEOUT_MS)
    );
  } catch (error) {
    // The link is gone locally either way; the person can remove the app from the site.
    const unanswered =
      error instanceof TypeError ||
      (error instanceof DOMException && error.name === "TimeoutError");
    if (!unanswered && !serverError(error)) throw error;
  }
}

/**
 * Forgets the link and signs it out on the server. It does not wait for a refresh under way, which
 * finds the link gone and signs out the token it brought.
 */
export async function unlink(): Promise<void> {
  const link = await changingLink(async () => {
    const stored = await readLink();
    await chrome.storage.local.remove(LINK_KEY);
    return stored;
  });
  if (link) await signOut(link);
}
