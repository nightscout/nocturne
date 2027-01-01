import { version } from "$app/env";
import type { ClientInit, HandleClientError } from "@sveltejs/kit/hooks";
import { createRemoteSignInFetch } from "#lib/api/auth-interceptor.js";
import { createShownAddressFetch } from "#lib/navigation/loaded-address.js";
import { unexpectedError } from "#lib/api/remote-messages.svelte.js";
import { clearIfSignedOut } from "#lib/stores/member-storage.js";
import { holdsUnsavedSignIn } from "#lib/components/auth/unsaved-sign-in.js";
import { watchPlanLinks } from "#lib/setup-plan/guide-plan.svelte.js";
import { isWrappedHostDocument } from "#lib/wrapped-host-document.js";

/** What the error report names a throw that carries no message, in every locale. */
// @wc-ignore
const UNNAMED_ERROR = "An unexpected error occurred";

const RELOADED_CHUNKS_KEY = "nocturne:preload-error-reloaded";

/**
 * What names the chunk a `vite:preloadError` is about: the build the tab runs and the error's
 * message, which carries the chunk's URL in Chrome and Firefox.
 */
function failedChunk(event: Event): string {
  const payload = "payload" in event ? event.payload : undefined;
  return `${version}|${payload instanceof Error ? payload.message : String(payload)}`;
}

/**
 * Clears what the browser kept for a member who signed out, takes the plan of a setup guide link
 * out of the address ({@link watchPlanLinks}) before anything reads the address, sends a person
 * whose command is refused with 401 to sign in ({@link createRemoteSignInFetch}), names the shown
 * address in requests for page data ({@link createShownAddressFetch}), and reloads the tab after a
 * chunk fails to load.
 *
 * A chunk that fails to load after a deploy usually belongs to the build this tab started on, so
 * one reload fetches the current one. The tab reloads at most once per failing chunk URL per build
 * per tab session, whenever the failure comes. A later deploy's chunk is a new key, so it may
 * reload again. WebKit's message names no URL, so there it is once per build. No reload happens
 * while {@link holdsUnsavedSignIn} is true; the failure is left to surface.
 */
export const init: ClientInit = () => {
  clearIfSignedOut();
  watchPlanLinks();
  window.fetch = createShownAddressFetch(createRemoteSignInFetch(window.fetch.bind(window)));
  window.addEventListener("vite:preloadError", (event) => {
    if (holdsUnsavedSignIn()) return;
    try {
      const chunk = failedChunk(event);
      const reloaded: string[] = JSON.parse(sessionStorage.getItem(RELOADED_CHUNKS_KEY) ?? "[]");
      if (reloaded.includes(chunk)) return;
      sessionStorage.setItem(RELOADED_CHUNKS_KEY, JSON.stringify([...reloaded, chunk]));
    } catch {
      return;
    }
    window.location.reload();
  });
};

/**
 * `text` with the page's own address, which a stack frame or a message that quotes `location`
 * holds, replaced by `page`.
 */
function withoutPageAddress(text: string, page: string): string {
  const { href, origin, pathname, search } = window.location;
  const addresses = [
    href,
    origin && pathname ? `${origin}${pathname}${search ?? ""}` : undefined,
    origin && pathname ? `${origin}${pathname}` : undefined,
    pathname,
  ];
  let result = text;
  for (const address of addresses) {
    if (address && address !== "/") result = result.split(address).join(page);
  }
  return result;
}

export const handleError: HandleClientError = ({ kind, error, event }) => {
  // An `error(...)` throw keeps its own status and message, and is not reported.
  if (kind === "app") return;

  const errorId = crypto.randomUUID();

  const reported =
    kind === "framework"
      ? error.message
      : error instanceof Error
        ? error.message
        : typeof error === "string"
          ? error
          : undefined;

  const reportedStack = error instanceof Error ? error.stack : undefined;

  console.error(`Error ID: ${errorId}`, error);

  // The wrapped host sends the app no report: its URL is the link's token.
  if (isWrappedHostDocument()) return { message: reported ?? unexpectedError(), errorId };

  // The route id names the page without the credential a clock face, guest or token URL holds.
  const route = event.route.id ?? undefined;
  const message =
    reported === undefined ? undefined : withoutPageAddress(reported, route ?? "[page]");
  const stack =
    reportedStack === undefined ? undefined : withoutPageAddress(reportedStack, route ?? "[page]");

  // Fire-and-forget — do not await, do not retry
  fetch("/api/otel/errors", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      message: message ?? UNNAMED_ERROR,
      stack,
      route,
      errorId,
    }),
  }).catch(() => {
    // Swallow — reporting failure should never mask the original error
  });

  return { message: message ?? unexpectedError(), errorId };
};
