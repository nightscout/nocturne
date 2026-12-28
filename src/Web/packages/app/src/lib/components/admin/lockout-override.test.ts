import { describe, it, expect, vi } from "vitest";
import { error } from "@sveltejs/kit";
import type { ConfirmQuestion } from "#lib/components/ui/confirm-dialog/index.js";
import { withLockoutOverride } from "./lockout-override.svelte";

function refusedUnlessForced() {
  return vi.fn(async (force: boolean) => {
    if (!force)
      error(409, {
        message: "Disabling this provider would leave accounts with no way to sign in",
        code: "would_lock_out_users",
      });
  });
}

describe("withLockoutOverride", () => {
  it("runs once without the override when the API accepts the change", async () => {
    const run = vi.fn(async (_force: boolean) => {});
    const confirmOverride = vi.fn(async () => true);

    await expect(withLockoutOverride("Google", run, confirmOverride)).resolves.toBe(true);

    expect(run.mock.calls).toEqual([[false]]);
    expect(confirmOverride).not.toHaveBeenCalled();
  });

  it("asks, naming the provider, and retries with the override when confirmed", async () => {
    const run = refusedUnlessForced();
    const confirmOverride = vi.fn(async (_question: ConfirmQuestion) => true);

    await expect(withLockoutOverride("Google", run, confirmOverride)).resolves.toBe(true);

    expect(run.mock.calls).toEqual([[false], [true]]);
    expect(confirmOverride.mock.calls[0][0].description).toContain('"Google"');
  });

  it("asks about Nocturne Relay when the change would leave members signing in only through it", async () => {
    const run = vi.fn(async (force: boolean) => {
      if (!force)
        error(409, {
          message:
            "Disabling this provider would leave 1 user(s) able to sign in only through Nocturne Relay.",
          code: "would_leave_relay_only",
        });
    });
    const confirmOverride = vi.fn(async (_question: ConfirmQuestion) => true);

    await expect(withLockoutOverride("Google", run, confirmOverride)).resolves.toBe(true);

    expect(run.mock.calls).toEqual([[false], [true]]);
    expect(confirmOverride.mock.calls[0][0].description).toContain("only through Nocturne Relay");
  });

  it("changes nothing when the override is declined", async () => {
    const run = refusedUnlessForced();

    await expect(withLockoutOverride("Google", run, async () => false)).resolves.toBe(false);

    expect(run.mock.calls).toEqual([[false]]);
  });

  it("lets any other failure through without asking", async () => {
    const run = vi.fn(async () => error(500, "boom"));
    const confirmOverride = vi.fn(async () => true);

    await expect(withLockoutOverride("Google", run, confirmOverride)).rejects.toMatchObject({
      status: 500,
    });

    expect(confirmOverride).not.toHaveBeenCalled();
  });

  it("lets a 409 that is not a lockout refusal through without asking", async () => {
    const run = vi.fn(async (_force: boolean) =>
      error(409, {
        message: "Identity providers come from configuration, so they are changed there.",
        code: "oidc_provider_config_managed",
      })
    );
    const confirmOverride = vi.fn(async () => true);

    await expect(withLockoutOverride("Google", run, confirmOverride)).rejects.toMatchObject({
      status: 409,
    });

    expect(run.mock.calls).toEqual([[false]]);
    expect(confirmOverride).not.toHaveBeenCalled();
  });
});
