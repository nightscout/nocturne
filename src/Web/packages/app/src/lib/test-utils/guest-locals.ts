import { AUTH_COOKIE_NAMES } from "#lib/config/auth-cookies.js";

/**
 * The locals `authenticateGuestSession` leaves on a request from a live guest whose grant holds
 * `scopes`, or no grant when `scopes` is null; `failure` makes the session read fail: an error is
 * thrown as a network failure, a number answers that status. The caller's test file mocks
 * `$app/env/private`, which the session read imports.
 */
export async function guestLocals(
  scopes: string[] | null,
  failure?: Error | number
): Promise<App.Locals> {
  const { authenticateGuestSession } = await import("#lib/server/guest-session-auth.js");
  const locals = { isAuthenticated: false, user: null } as unknown as App.Locals;
  const api = async () => {
    if (failure instanceof Error) throw failure;
    if (failure !== undefined) return new Response("failed", { status: failure });
    return new Response(
      JSON.stringify({
        isAuthenticated: true,
        permissions: scopes ?? [],
        ...(scopes === null ? {} : { grant: { scopes } }),
      }),
      { status: 200, headers: { "Content-Type": "application/json" } }
    );
  };
  await authenticateGuestSession(
    {
      request: new Request("https://rhys.nocturne.test/"),
      cookies: {
        get: (name: string) =>
          name === AUTH_COOKIE_NAMES.guestSession ? "guest-cookie" : undefined,
        set: () => {},
      },
      locals,
    } as unknown as Parameters<typeof authenticateGuestSession>[0],
    "http://api.internal",
    api as typeof fetch
  );
  return locals;
}
