import { describe, expect, it, vi } from "vitest";
import { isRedirect, type Cookies } from "@sveltejs/kit";
import { MigrationJobState } from "#lib/api/index.js";
import { load } from "./+page.server";

type LoadEvent = Parameters<typeof load>[0];

/** What a signed-out visitor to setup gets: the page's data, or where they are sent. */
async function visit(
  search: string,
  {
    setupRequired = false,
    tenantless = false,
  }: { setupRequired?: boolean; tenantless?: boolean } = {}
) {
  const event = {
    url: new URL(`https://acme.nocturne.test/setup${search}`),
    locals: {
      isAuthenticated: false,
      apiClient: {
        passkey: {
          getAuthStatus: async () => {
            if (tenantless) throw new Error("no tenant to report on");
            return { setupRequired };
          },
        },
      },
    },
    cookies: { get: () => undefined } as unknown as Cookies,
    parent: async () => ({ tenantless }),
  } as unknown as LoadEvent;
  try {
    return await load(event);
  } catch (thrown) {
    if (isRedirect(thrown)) return thrown.location;
    throw thrown;
  }
}

describe("the setup page for a signed-out visitor", () => {
  it.each([{ tenantless: false }, { tenantless: true }])(
    "sends them to sign in once setup is closed (%o)",
    async (host) => {
      expect(await visit("", host)).toBe("/auth/login?returnUrl=%2Fsetup");
    }
  );

  it.each([{ tenantless: false }, { tenantless: true }])(
    "stays to say why when a refused provider sign-in returns once setup is closed (%o)",
    async (host) => {
      expect(await visit("?reason=not_a_member", host)).toMatchObject({
        closed: true,
        setupRequired: false,
      });
    }
  );

  it("shows the wizard, not the closed page, while setup is open", async () => {
    const data = await visit("?reason=sign_in_failed", { setupRequired: true });

    expect(data).toMatchObject({ setupRequired: true });
    expect(data).not.toHaveProperty("closed");
  });
});

describe("the setup page for the signed-in owner", () => {
  async function open(onboardingCompleted: boolean) {
    const getHistory = vi.fn(async () => [{ id: "job-1", state: MigrationJobState.Running }]);
    const event = {
      url: new URL("https://acme.nocturne.test/setup"),
      locals: {
        isAuthenticated: true,
        effectivePermissions: ["*"],
        apiClient: {
          passkey: { getAuthStatus: async () => ({ onboardingCompleted }) },
          migration: { getHistory },
          configuration: { getAllConnectorStatus: async () => [] },
          services: { getActiveDataSources: async () => [] },
          tenantSettings: { getUnitsAndTimezone: async () => ({}) },
        },
      },
      cookies: { get: () => undefined } as unknown as Cookies,
      parent: async () => ({ tenantless: false }),
    } as unknown as LoadEvent;
    return { data: await load(event), getHistory };
  }

  it("says where an open setup goes on, from what the site has", async () => {
    const { data } = await open(false);

    expect(data).toMatchObject({ hub: false, resume: { step: "import", jobId: "job-1" } });
  });

  it("asks nothing about the steps once setup is complete", async () => {
    const { data, getHistory } = await open(true);

    expect(data).toMatchObject({ hub: true, resume: null });
    expect(getHistory).not.toHaveBeenCalled();
  });
});
