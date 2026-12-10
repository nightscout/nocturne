import { beforeEach, describe, expect, it, vi } from "vitest";
import { answerUnauthorizedQuery } from "#lib/server/unauthorized-query.js";

const getMyTenants = vi.fn();
let isAuthenticated: boolean;

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      isAuthenticated,
      isShareHost: false,
      signInAddress: () => "/auth/login?returnUrl=%2Fsettings%2Fdata-quality",
      answerUnauthorizedQuery(): never {
        return answerUnauthorizedQuery(this);
      },
      apiClient: { myTenants: { getMyTenants } },
    },
    url: new URL("https://nocturne.run/settings"),
    request: new Request("https://nocturne.run/settings"),
  }),
  query: (fn: unknown) => fn,
}));

const { getCurrentTenantId } = await import("./current-tenant.remote");

const SIGN_IN = {
  status: 302,
  location: "/auth/login?returnUrl=%2Fsettings%2Fdata-quality",
};

describe("getCurrentTenantId", () => {
  beforeEach(() => {
    isAuthenticated = true;
    getMyTenants.mockReset();
  });

  it("asks only for the reachable tenants", async () => {
    getMyTenants.mockResolvedValue([{ id: "tenant-1", slug: "sleepy" }]);

    const id = await getCurrentTenantId();

    expect(getMyTenants).toHaveBeenCalledWith(true);
    expect(id).toBe("tenant-1");
  });

  it("sends a signed-out caller to sign in, returning to the page, without asking the API", async () => {
    isAuthenticated = false;

    await expect(getCurrentTenantId()).rejects.toMatchObject(SIGN_IN);
    expect(getMyTenants).not.toHaveBeenCalled();
  });

  it("sends a session the API refuses to sign in, returning to the page", async () => {
    getMyTenants.mockRejectedValue({ status: 401 });

    await expect(getCurrentTenantId()).rejects.toMatchObject(SIGN_IN);
  });

  it("reports a failure that is not a refusal as a failure, not a sign-in", async () => {
    const logged = vi.spyOn(console, "error").mockImplementation(() => {});
    getMyTenants.mockRejectedValue({ status: 500 });

    const rejection = await getCurrentTenantId().catch(
      (thrown: unknown) => thrown
    );

    expect(rejection).toMatchObject({ status: 500 });
    expect(rejection).not.toHaveProperty("location");
    logged.mockRestore();
  });
});
