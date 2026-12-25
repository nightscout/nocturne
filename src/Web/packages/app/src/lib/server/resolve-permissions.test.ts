import { describe, expect, it } from "vitest";
import { readPermissions } from "./resolve-permissions";

/** What the generated client throws for a status the operation declares no response type for. */
function apiException(status: number) {
  return Object.assign(new Error("An unexpected server error occurred."), {
    status,
    response: "",
  });
}

function shareLocals(getMyPermissions: () => Promise<unknown>): App.Locals {
  return {
    isShareHost: true,
    apiClient: { myPermissions: { getMyPermissions } },
  } as unknown as App.Locals;
}

describe("readPermissions on a share host", () => {
  it("reports the grant the API returns", async () => {
    const locals = shareLocals(async () => ({ scopes: ["glucose.read"] }));

    await expect(readPermissions(locals)).resolves.toEqual({ scopes: ["glucose.read"] });
  });

  it.each([401, 403, 410, 422])(
    "reports no grant when the API refuses with a %i",
    async (status) => {
      const locals = shareLocals(async () => Promise.reject(apiException(status)));

      await expect(readPermissions(locals)).resolves.toEqual({});
    }
  );

  it.each([
    ["a 500", apiException(500)],
    ["a 503", apiException(503)],
    ["an unreachable API", new TypeError("fetch failed")],
  ])("rejects on %s, rather than reporting no grant", async (_name, failure) => {
    const locals = shareLocals(async () => Promise.reject(failure));

    await expect(readPermissions(locals)).rejects.toBe(failure);
  });
});
