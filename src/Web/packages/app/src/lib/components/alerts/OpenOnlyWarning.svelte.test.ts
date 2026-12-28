import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { ChannelType } from "@nocturne/api-client";

vi.mock("#lib/api/generated/systems.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getChannelStatuses: () =>
      remoteQuery(() => ({ channels: [{ channelType: "in_app", deliversWhileClosed: false }] })),
  };
});

import OpenOnlyWarning from "./OpenOnlyWarning.svelte";
import type { ChannelDef } from "./types";

const channels: ChannelDef[] = [{ _uid: "a", channelType: ChannelType.InApp, destination: "" }];

const warning = () => page.getByText(/Nocturne cannot wake you with this\./);
const add = () => page.getByText(/add a place such as Telegram, WhatsApp\s+or\s+email/);

describe("OpenOnlyWarning", () => {
  it("tells a reader who can change the rule what to add", async () => {
    await render(OpenOnlyWarning, { channels, canEdit: true });

    await expect.element(warning()).toBeVisible();
    await expect.element(add()).toBeVisible();
  });

  it("tells a reader who cannot change the rule only what is wrong", async () => {
    await render(OpenOnlyWarning, { channels, canEdit: false });

    await expect.element(warning()).toBeVisible();
    expect(add().elements()).toHaveLength(0);
  });
});
