import { beforeEach, describe, it, expect, vi } from "vitest";
import { errorStatus } from "#lib/forms/submit-error.js";
import { answerUnauthorizedQuery } from "#lib/server/unauthorized.js";
import { guestLocals } from "#lib/test-utils/guest-locals.js";

vi.mock("$app/env/private", () => ({
  ForwardedHeaders__ForwardLimit: undefined,
  ForwardedHeaders__KnownNetworks: undefined,
  ForwardedHeaders__KnownProxies: undefined,
  INSTANCE_KEY: "an-instance-signing-secret",
}));

let locals: Record<string, unknown>;

vi.mock("$app/server", async () =>
  (await import("#lib/test-utils/app-server-stub.js")).appServerStub(() => ({ locals }))
);

const { getShellSession } = await import("./shell-session.remote");
const { getStatus } = await import("./generated/status.generated.remote");

function api(
  overrides: { permissions?: () => Promise<unknown>; status?: () => Promise<unknown> } = {}
) {
  return {
    myPermissions: {
      getMyPermissions: overrides.permissions ?? (async () => ({ scopes: ["glucose.read"] })),
    },
    status: { getStatus: overrides.status ?? (async () => ({ anonymousReadAccess: true })) },
  };
}

async function rejectionStatus(call: () => Promise<unknown>): Promise<number | undefined> {
  try {
    await call();
  } catch (rejection) {
    return errorStatus(rejection);
  }
  throw new Error("expected the probe to reject");
}

function shareLocals(status: () => Promise<unknown>) {
  const share: Record<string, unknown> = {
    isAuthenticated: false,
    isShareHost: true,
    apiClient: api({ status }),
  };
  share.answerUnauthorizedQuery = vi.fn(() => answerUnauthorizedQuery(share as never));
  return share;
}

let consoleError: ReturnType<typeof vi.spyOn>;

beforeEach(() => {
  consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
  consoleError.mockClear();
});

describe("getShellSession", () => {
  it("reports the signed-in member the hooks resolved", async () => {
    locals = {
      isAuthenticated: true,
      user: { subjectId: "s1" },
      effectivePermissions: ["*"],
      limitTo24Hours: true,
      apiClient: api(),
    };

    await expect(getShellSession()).resolves.toMatchObject({
      subjectId: "s1",
      scopes: ["*"],
      limitTo24Hours: true,
    });
  });

  it("rejects when the hooks could not read the session, rather than reporting a sign-out", async () => {
    locals = { isAuthenticated: false, user: null, sessionUnreadable: true, apiClient: api() };

    await expect(rejectionStatus(() => getShellSession())).resolves.toBe(503);
  });

  it.each([
    ["a 5xx", 502],
    ["an unreachable API", new TypeError("fetch failed")],
  ])(
    "rejects on a guest whose session read hit %s, rather than reporting no grant",
    async (_name, failure) => {
      locals = { ...(await guestLocals(["glucose.read"], failure)), apiClient: api() };

      await expect(rejectionStatus(() => getShellSession())).resolves.toBe(503);
    }
  );

  it("reports the grant the guest's session read left on locals, without asking the permissions API", async () => {
    const permissions = vi.fn(async () => ({ scopes: [] }));
    locals = {
      ...(await guestLocals(["glucose.read"])),
      apiClient: api({ permissions }),
    };

    await expect(getShellSession()).resolves.toMatchObject({
      isGuestSession: true,
      scopes: ["glucose.read"],
    });
    expect(permissions).not.toHaveBeenCalled();
  });

  it("reports a share link the API no longer grants as revoked", async () => {
    locals = shareLocals(async () => ({ anonymousReadAccess: false }));

    await expect(getShellSession()).resolves.toMatchObject({ shareLinkLive: false });
  });

  it("reports a share link the API still grants as live", async () => {
    locals = shareLocals(async () => ({ anonymousReadAccess: true }));

    await expect(getShellSession()).resolves.toMatchObject({ shareLinkLive: true });
  });

  it.each([
    ["an unreachable API", new TypeError("fetch failed")],
    ["a 500", { status: 500 }],
    ["a 502", { status: 502 }],
    ["a 503", { status: 503 }],
    ["a 410, which the shell keeps as an outage on purpose", { status: 410 }],
    ["a 422, which the shell keeps as an outage on purpose", { status: 422 }],
  ])(
    "rejects on a share host whose status lookup hit %s, rather than reporting the link revoked",
    async (_name, failure) => {
      locals = shareLocals(async () => Promise.reject(failure));

      await expect(getShellSession()).rejects.toMatchObject({
        status: 503,
        body: { message: "Session unavailable" },
      });
    }
  );

  it.each([
    ["a 400", 400],
    ["a 401, which a share host answers with a plain refusal", 401],
    ["a 403", 403],
    ["a 404", 404],
    ["a 409", 409],
    ["a 429", 429],
  ])(
    "reports the share link revoked when the status lookup answered %s, which is a verdict",
    async (_name, status) => {
      locals = shareLocals(async () => Promise.reject({ status }));

      await expect(getShellSession()).resolves.toMatchObject({ shareLinkLive: false });
      expect(consoleError).not.toHaveBeenCalled();
    }
  );

  it("answers a 401 on the status lookup through the request's unauthorized handler", async () => {
    locals = shareLocals(async () => Promise.reject({ status: 401 }));

    await expect(getShellSession()).resolves.toMatchObject({ shareLinkLive: false });
    expect(locals.answerUnauthorizedQuery).toHaveBeenCalledOnce();
  });

  it("does not read the status off a host that is not a share host", async () => {
    const status = vi.fn(async () => ({ anonymousReadAccess: false }));
    locals = { isAuthenticated: false, isShareHost: false, apiClient: api({ status }) };

    await expect(getShellSession()).resolves.toMatchObject({ shareLinkLive: true });
    expect(status).not.toHaveBeenCalled();
  });

  it("reports no grant when the API refuses the lookup, which is a verdict", async () => {
    locals = {
      isAuthenticated: false,
      isShareHost: true,
      apiClient: api({ permissions: async () => Promise.reject({ status: 403 }) }),
    };

    await expect(getShellSession()).resolves.toMatchObject({ scopes: [] });
  });
});

describe("the generated share-status query the shell reads", () => {
  it("answers a 410 from the API with its own status, and does not log it", async () => {
    locals = shareLocals(async () => Promise.reject({ status: 410 }));

    await expect(rejectionStatus(() => getStatus())).resolves.toBe(410);
    expect(consoleError).not.toHaveBeenCalled();
  });

  it("answers a 503 from the API as a 500, and logs it", async () => {
    locals = shareLocals(async () => Promise.reject({ status: 503 }));

    await expect(rejectionStatus(() => getStatus())).resolves.toBe(500);
    expect(consoleError).toHaveBeenCalledOnce();
  });
});
