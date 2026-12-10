import type { ClientInit, HandleClientError } from "@sveltejs/kit/hooks";
import { createRemoteSignInFetch } from "#lib/api/auth-interceptor.js";
import { clearIfSignedOut } from "#lib/stores/member-storage.js";
import { isWrappedHostDocument } from "#lib/wrapped-host-document.js";

const PRELOAD_RELOAD_KEY = "nocturne:preload-error-reload";
const PRELOAD_RELOAD_WINDOW_MS = 10_000;

/**
 * Clears what the browser kept for a member who signed out, sends a person
 * whose command is refused with 401 to sign in
 * ({@link createRemoteSignInFetch}), and reloads the tab once after a chunk
 * fails to load.
 *
 * A chunk that fails to load after a deploy usually belongs to the build this
 * tab started on, so one reload fetches the current one. A second failure
 * within the window is left to surface, so a chunk that is genuinely missing
 * cannot reload the tab in a loop.
 */
export const init: ClientInit = () => {
  clearIfSignedOut();
  window.fetch = createRemoteSignInFetch(window.fetch.bind(window));
  window.addEventListener("vite:preloadError", () => {
    try {
      const last = Number(sessionStorage.getItem(PRELOAD_RELOAD_KEY));
      if (Date.now() - last < PRELOAD_RELOAD_WINDOW_MS) return;
      sessionStorage.setItem(PRELOAD_RELOAD_KEY, String(Date.now()));
    } catch {
      return;
    }
    window.location.reload();
  });
};

/**
 * `text` with the page's own address, which a stack frame or a message that
 * quotes `location` holds, replaced by `page`.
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
          : "An unexpected error occurred";

  const reportedStack = error instanceof Error ? error.stack : undefined;

  console.error(`Error ID: ${errorId}`, error);

  // The wrapped host sends the app no report: its URL is the link's token.
  if (isWrappedHostDocument()) return { message: reported, errorId };

  // The route id names the page without the credential a clock face, guest or token URL holds.
  const route = event.route.id ?? undefined;
  const message = withoutPageAddress(reported, route ?? "[page]");
  const stack =
    reportedStack === undefined
      ? undefined
      : withoutPageAddress(reportedStack, route ?? "[page]");

  // Fire-and-forget — do not await, do not retry
  fetch("/api/otel/errors", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      message,
      stack,
      route,
      errorId,
    }),
  }).catch(() => {
    // Swallow — reporting failure should never mask the original error
  });

  return { message, errorId };
};
