import { describe, it, expect, vi } from "vitest";
import { error } from "@sveltejs/kit";
import type { MessageState } from "#lib/hooks/message-state.svelte.js";
import { runProviderAction } from "./provider-action.svelte";

function message_holder(): MessageState {
  return { current: null, success: vi.fn(), error: vi.fn(), neutral: vi.fn(), clear: vi.fn() };
}

describe("runProviderAction", () => {
  it("clears the message when the change went through", async () => {
    const message = message_holder();

    await expect(runProviderAction(message, async () => true, "Failed.")).resolves.toBe(true);
    expect(message.clear).toHaveBeenCalledTimes(1);
    expect(message.error).not.toHaveBeenCalled();
    expect(message.neutral).not.toHaveBeenCalled();
  });

  it("says Nocturne did not change the provider when the person declined", async () => {
    const message = message_holder();

    await expect(runProviderAction(message, async () => false, "Failed.")).resolves.toBe(false);
    expect(message.neutral).toHaveBeenCalledWith("Nocturne did not change the provider.");
    expect(message.error).not.toHaveBeenCalled();
  });

  it("answers a failure with the caller's sentence for a fault", async () => {
    const message = message_holder();
    const run = async () => error(500, "boom");

    await expect(runProviderAction(message, run, "Failed to delete provider.")).resolves.toBe(
      false
    );
    expect(message.error).toHaveBeenCalledWith("Failed to delete provider.");
  });

  it("tells a refusal while the providers come from configuration where to change them", async () => {
    const message = message_holder();
    const run = async () =>
      error(409, {
        message: "Identity providers come from configuration, so they are changed there.",
        code: "oidc_provider_config_managed",
      });

    await expect(runProviderAction(message, run, "Failed to delete provider.")).resolves.toBe(
      false
    );
    expect(message.error).toHaveBeenCalledWith(
      "Identity providers come from configuration. Change them there."
    );
  });
});
