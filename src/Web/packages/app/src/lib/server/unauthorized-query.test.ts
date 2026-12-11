import { describe, it, expect } from "vitest";
import { isHttpError, isRedirect } from "@sveltejs/kit";
import { signInAddressForRequest } from "./request-sign-in";
import { answerUnauthorizedQuery } from "./unauthorized-query";

const ENDPOINT = "https://nocturne.test/_app/remote/abc123/getThing";

/**
 * The locals of a query the browser calls, as the hooks leave them. `referer`
 * is the page the browser says made the call.
 */
function browserQuery(isShareHost: boolean, referer?: string) {
  const request = new Request(ENDPOINT, {
    headers: {
      "x-forwarded-host": "nocturne.test",
      ...(referer === undefined ? {} : { referer }),
    },
  });
  const hookEvent = { isRemoteRequest: true, request, url: new URL(ENDPOINT) };
  return {
    isShareHost,
    signInAddress: () => signInAddressForRequest(hookEvent),
  };
}

function answerFor(locals: ReturnType<typeof browserQuery>): unknown {
  try {
    answerUnauthorizedQuery(locals);
  } catch (thrown) {
    return thrown;
  }
  throw new Error("the answer returned without throwing");
}

describe("answerUnauthorizedQuery", () => {
  it("fails on a share host rather than sending the viewer to sign in", () => {
    const thrown = answerFor(browserQuery(true, "https://nocturne.test/"));

    expect(isHttpError(thrown) && thrown.status).toBe(401);
    expect(thrown).not.toHaveProperty("location");
  });

  it("sends an expired session to sign in, returning to the page it was on", () => {
    const thrown = answerFor(
      browserQuery(false, "https://nocturne.test/people/wall?group=family")
    );

    expect(isRedirect(thrown)).toBe(true);
    expect(thrown).toMatchObject({
      status: 302,
      location: `/auth/login?returnUrl=${encodeURIComponent("/people/wall?group=family")}`,
    });
  });

  it("sends an expired session to the bare sign-in address when the page is not known", () => {
    expect(
      answerFor(browserQuery(false, "https://evil.test/steal"))
    ).toMatchObject({
      status: 302,
      location: "/auth/login",
    });
  });
});
