import { describe, it, expect } from "vitest";
import { error } from "@sveltejs/kit";
import { providerActionNotice } from "./provider-action.svelte";

describe("providerActionNotice", () => {
  it("answers nothing when the change went through", async () => {
    await expect(providerActionNotice(async () => true, "Failed.")).resolves.toBeNull();
  });

  it("says Nocturne did not change the provider when the person declined", async () => {
    await expect(providerActionNotice(async () => false, "Failed.")).resolves.toEqual({
      text: "Nocturne did not change the provider.",
      failed: false,
    });
  });

  it("answers a failure with the caller's sentence for a fault", async () => {
    const run = async () => error(500, "boom");

    await expect(providerActionNotice(run, "Failed to delete provider.")).resolves.toEqual({
      text: "Failed to delete provider.",
      failed: true,
    });
  });

  it("tells a refusal while the providers come from configuration where to change them", async () => {
    const run = async () =>
      error(409, {
        message: "Identity providers come from configuration, so they are changed there.",
        code: "oidc_provider_config_managed",
      });

    await expect(providerActionNotice(run, "Failed to delete provider.")).resolves.toEqual({
      text: "Identity providers come from configuration. Change them there.",
      failed: true,
    });
  });
});
