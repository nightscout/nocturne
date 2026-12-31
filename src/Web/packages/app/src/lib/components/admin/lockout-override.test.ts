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
        affectedUserCount: 2,
      });
  });
}

describe("withLockoutOverride", () => {
  it("runs once without the override when the API accepts the change", async () => {
    const run = vi.fn(async (_force: boolean) => {});
    const confirmOverride = vi.fn(async () => true);

    await expect(withLockoutOverride("disable", "Google", run, confirmOverride)).resolves.toBe(
      true
    );

    expect(run.mock.calls).toEqual([[false]]);
    expect(confirmOverride).not.toHaveBeenCalled();
  });

  it("asks, naming the provider, and retries with the override when confirmed", async () => {
    const run = refusedUnlessForced();
    const confirmOverride = vi.fn(async (_question: ConfirmQuestion) => true);

    await expect(withLockoutOverride("disable", "Google", run, confirmOverride)).resolves.toBe(
      true
    );

    expect(run.mock.calls).toEqual([[false], [true]]);
    expect(confirmOverride.mock.calls[0][0]).toMatchObject({
      title: 'Disable "Google"?',
      description:
        "People who can sign in only through it: 2. They cannot sign in until you enable it again or an administrator gives them a recovery code.",
      confirmLabel: "Disable",
    });
  });

  it("names a deletion as one, and does not offer to enable the provider again", async () => {
    const confirmOverride = vi.fn(async (_question: ConfirmQuestion) => true);

    await withLockoutOverride("delete", "Google", refusedUnlessForced(), confirmOverride);

    expect(confirmOverride.mock.calls[0][0]).toMatchObject({
      title: 'Delete "Google"?',
      description:
        "People who can sign in only through it: 2. They cannot sign in until an administrator gives them a recovery code.",
      confirmLabel: "Delete",
    });
  });

  it("still asks when the refusal carries no number", async () => {
    const run = vi.fn(async (force: boolean) => {
      if (!force) error(409, { message: "Refused", code: "would_lock_out_users" });
    });
    const confirmOverride = vi.fn(async (_question: ConfirmQuestion) => true);

    await expect(withLockoutOverride("disable", "Google", run, confirmOverride)).resolves.toBe(
      true
    );

    expect(confirmOverride.mock.calls[0][0].description).toMatch(
      /^Some people can sign in only through it\. They/
    );
  });

  it("asks about Nocturne Relay when the change would leave members signing in only through it", async () => {
    const run = vi.fn(async (force: boolean) => {
      if (!force)
        error(409, {
          message:
            "Disabling this provider would leave 1 user(s) able to sign in only through Nocturne Relay.",
          code: "would_leave_relay_only",
          affectedUserCount: 1,
        });
    });
    const confirmOverride = vi.fn(async (_question: ConfirmQuestion) => true);

    await expect(withLockoutOverride("disable", "Google", run, confirmOverride)).resolves.toBe(
      true
    );

    expect(run.mock.calls).toEqual([[false], [true]]);
    expect(confirmOverride.mock.calls[0][0].description).toBe(
      "People who will then sign in only through Nocturne Relay: 1. When the relay stops, they cannot sign in until an administrator gives them a recovery code."
    );
  });

  it("changes nothing when the override is declined", async () => {
    const run = refusedUnlessForced();

    await expect(withLockoutOverride("disable", "Google", run, async () => false)).resolves.toBe(
      false
    );

    expect(run.mock.calls).toEqual([[false]]);
  });

  it("lets any other failure through without asking", async () => {
    const run = vi.fn(async () => error(500, "boom"));
    const confirmOverride = vi.fn(async () => true);

    await expect(
      withLockoutOverride("disable", "Google", run, confirmOverride)
    ).rejects.toMatchObject({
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

    await expect(
      withLockoutOverride("disable", "Google", run, confirmOverride)
    ).rejects.toMatchObject({
      status: 409,
    });

    expect(run.mock.calls).toEqual([[false]]);
    expect(confirmOverride).not.toHaveBeenCalled();
  });
});
