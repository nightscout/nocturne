import { beforeEach, describe, expect, it, vi } from "vitest";
import { SETUP_TENANT_COOKIE } from "#lib/server/request-host.js";

let event: Record<string, unknown>;

vi.mock("$app/server", async () =>
  (await import("#lib/test-utils/app-server-stub.js")).appServerStub(() => event)
);

const { markSetupComplete } = await import("./setup.remote");

const completeOnboarding = vi.fn();
const jar = new Map<string, string>();

beforeEach(() => {
  vi.spyOn(console, "error").mockImplementation(() => {});
  completeOnboarding.mockReset().mockResolvedValue(undefined);
  jar.clear();
  jar.set(SETUP_TENANT_COOKIE, "sleepy");
  event = {
    url: new URL("https://sleepy.nocturne.test/setup"),
    locals: { apiClient: { passkey: { completeOnboarding } } },
    cookies: {
      set: (name: string, value: string) => jar.set(name, value),
      delete: (name: string) => jar.delete(name),
    },
  };
});

describe("marking setup complete", () => {
  it("records the completion through the API, lets the browser in and forgets the setup tenant", async () => {
    await expect(markSetupComplete()).resolves.toEqual({ success: true, completed: true });

    expect(completeOnboarding).toHaveBeenCalledOnce();
    expect(jar.get("nocturne-setup-complete")).toBe("true");
    expect(jar.has(SETUP_TENANT_COOKIE)).toBe(false);
  });

  it.each([
    ["a refusal that carries a problem code", { status: 403, code: "missing_scope" }],
    ["an outage", new Error("socket closed")],
  ])(
    "answers that the server did not record it after %s, and still lets the browser in",
    async (_name, failure) => {
      completeOnboarding.mockRejectedValue(failure);

      await expect(markSetupComplete()).resolves.toEqual({ success: true, completed: false });

      expect(jar.get("nocturne-setup-complete")).toBe("true");
      expect(jar.has(SETUP_TENANT_COOKIE)).toBe(false);
    }
  );
});
