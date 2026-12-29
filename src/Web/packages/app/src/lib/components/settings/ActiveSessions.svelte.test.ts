import { page as pageState } from "$app/state";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect, beforeEach, vi } from "vitest";

let revokeImpl: () => Promise<unknown>;
let unread: unknown;
let withCurrent = false;

vi.mock("#lib/api/generated/sessions.generated.remote.js", () => ({
  list: () =>
    unread ??
    remoteQuery(
      () => [
        {
          sessionId: "other-session",
          deviceDescription: "Firefox on Linux",
          isCurrent: false,
          lastActiveAt: "2026-09-01T00:00:00Z",
          expiresAt: "2026-10-01T00:00:00Z",
        },
        ...(withCurrent
          ? [
              {
                sessionId: "this-session",
                deviceDescription: "Chrome on Windows",
                isCurrent: true,
                lastActiveAt: "2026-09-02T00:00:00Z",
                expiresAt: "2026-10-01T00:00:00Z",
              },
            ]
          : []),
      ],
      { refresh: () => Promise.resolve() }
    ),
  revoke: () => revokeImpl(),
  revokeOthers: () => Promise.resolve({}),
}));

import ActiveSessions from "./ActiveSessions.svelte";

// A rejected generated remote function is SvelteKit's `HttpError`: a plain
// `{ status, body }` with no `Error` in its prototype chain.
function rejection(status: number, message: string) {
  return Promise.reject({ status, body: { message } });
}

async function attemptRevoke() {
  await render(ActiveSessions);

  await page.getByRole("button", { name: "Sign out", exact: true }).click();
  await page.getByRole("button", { name: "Sign out", exact: true }).last().click();
}

describe("ActiveSessions", () => {
  beforeEach(() => {
    revokeImpl = () => Promise.resolve({});
    withCurrent = false;
    pageState.data = {};
  });

  it("lists the other sessions and offers to end only its own when it came from a sign-in link", async () => {
    withCurrent = true;
    pageState.data = { isHandedOffSession: true };
    await render(ActiveSessions);

    await expect.element(page.getByText("Firefox on Linux")).toBeInTheDocument();
    await expect
      .element(page.getByText("Sign in again to sign out your other sessions."))
      .toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Sign out everywhere else" }))
      .not.toBeInTheDocument();
    expect(page.getByRole("button", { name: "Sign out", exact: true }).elements()).toHaveLength(1);
  });

  it("confirms a signed out session with a plain banner, no wash", async () => {
    await attemptRevoke();

    const banner = page.getByRole("status");
    await expect.element(banner).toMatchTextContent("Session signed out.");
    expect(banner.element().querySelector("canvas")).toBeNull();
  });

  it("shows the server's reason when signing out a session is refused", async () => {
    revokeImpl = () => rejection(409, "That session was already signed out elsewhere.");

    await attemptRevoke();

    await expect
      .element(page.getByText("That session was already signed out elsewhere."))
      .toBeInTheDocument();
  });

  it("confirms signing out every other session with a plain banner, no wash", async () => {
    await render(ActiveSessions);

    await page.getByRole("button", { name: "Sign out everywhere else" }).click();
    await page.getByRole("button", { name: "Sign out", exact: true }).last().click();

    const banner = page.getByRole("status");
    await expect.element(banner).toMatchTextContent("All other sessions signed out.");
    expect(banner.element().querySelector("canvas")).toBeNull();
  });

  it("answers a 404 with the caller's own wording", async () => {
    revokeImpl = () => rejection(404, "Not Found");

    await attemptRevoke();

    await expect
      .element(page.getByText("Failed to sign out the session. Try again."))
      .toBeInTheDocument();
  });

  it("keeps a server fault behind the component's own wording", async () => {
    revokeImpl = () => rejection(500, "npgsql: connection reset");

    await attemptRevoke();

    await expect
      .element(page.getByText("Failed to sign out the session. Try again."))
      .toBeInTheDocument();
    await expect.element(page.getByText("npgsql: connection reset")).not.toBeInTheDocument();
  });
});

describe("a list that is not read", () => {
  afterEach(() => {
    unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    unread = pendingQuery();
    await render(ActiveSessions);

    await expect.element(page.getByRole("status", { name: "Loading" }).first()).toBeVisible();
    expect(page.getByText("No active sessions found").elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    unread = remoteQueryError(new Error("no answer"));
    await render(ActiveSessions);

    await expect
      .element(page.getByText("Could not load the sessions. Reload the page to try again."))
      .toBeVisible();
    expect(page.getByText("No active sessions found").elements()).toHaveLength(0);
  });
});
