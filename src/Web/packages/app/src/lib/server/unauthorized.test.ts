import { describe, it, expect } from "vitest";
import { isHttpError, isRedirect } from "@sveltejs/kit";
import { signInAddressForRequest } from "./request-sign-in";
import { answerUnauthorizedCommand, answerUnauthorizedQuery } from "./unauthorized";

const ENDPOINT = "https://nocturne.test/_app/remote/abc123/getThing";

/**
 * The locals of a query the browser calls, as the hooks leave them. `referer` is the page the
 * browser says made the call.
 */
function browserQuery(
  isShareHost: boolean,
  referer?: string,
  guestLinkExpired = false,
  isGuestSession = false
) {
  const request = new Request(ENDPOINT, {
    headers: {
      "x-forwarded-host": "nocturne.test",
      ...(referer === undefined ? {} : { referer }),
    },
  });
  const hookEvent = {
    isRemoteRequest: true,
    isDataRequest: false,
    request,
    url: new URL(ENDPOINT),
  };
  return {
    isShareHost,
    isGuestSession,
    guestLinkExpired,
    signInAddress: () => signInAddressForRequest(hookEvent),
  };
}

function thrownBy(answer: () => never): unknown {
  try {
    answer();
  } catch (thrown) {
    return thrown;
  }
  throw new Error("the answer returned without throwing");
}

const answerFor = (locals: ReturnType<typeof browserQuery>) =>
  thrownBy(() => answerUnauthorizedQuery(locals));

const GUEST_LINK_EXPIRED = {
  status: 401,
  body: { message: "Guest link expired", code: "guest_link_expired" },
};

describe("answerUnauthorizedQuery", () => {
  it("fails on a share host rather than sending the viewer to sign in", () => {
    const thrown = answerFor(browserQuery(true, "https://nocturne.test/"));

    expect(isHttpError(thrown) && thrown.status).toBe(401);
    expect(thrown).not.toHaveProperty("location");
  });

  it("fails a live guest with a plain 401 rather than sending it to sign in", () => {
    const thrown = answerFor(browserQuery(false, "https://nocturne.test/reports", false, true));

    expect(isRedirect(thrown)).toBe(false);
    expect(thrown).toMatchObject({ status: 401, body: { message: "Unauthorized" } });
    expect(thrown).not.toMatchObject({ body: { code: expect.anything() } });
  });

  it("sends an expired session to sign in, returning to the page it was on", () => {
    const thrown = answerFor(browserQuery(false, "https://nocturne.test/people/wall?group=family"));

    expect(isRedirect(thrown)).toBe(true);
    expect(thrown).toMatchObject({
      status: 302,
      location: `/auth/login?returnUrl=${encodeURIComponent("/people/wall?group=family")}`,
    });
  });

  it("sends an expired session to the bare sign-in address when the page is not known", () => {
    expect(answerFor(browserQuery(false, "https://evil.test/steal"))).toMatchObject({
      status: 302,
      location: "/auth/login",
    });
  });

  it("tells a browser whose guest link has ended that it expired, rather than sending it to sign in", () => {
    const thrown = answerFor(browserQuery(false, "https://nocturne.test/reports", true));

    expect(isRedirect(thrown)).toBe(false);
    expect(thrown).toMatchObject(GUEST_LINK_EXPIRED);
  });
});

describe("answerUnauthorizedCommand", () => {
  it("refuses a signed-out caller with a plain 401, which the browser answers with sign-in", () => {
    const thrown = thrownBy(() => answerUnauthorizedCommand({ guestLinkExpired: false }));

    expect(isHttpError(thrown) && thrown.status).toBe(401);
    expect(thrown).not.toMatchObject({ body: { code: expect.anything() } });
  });

  it("tells a browser whose guest link has ended that it expired", () => {
    const thrown = thrownBy(() => answerUnauthorizedCommand({ guestLinkExpired: true }));

    expect(thrown).toMatchObject(GUEST_LINK_EXPIRED);
  });
});
