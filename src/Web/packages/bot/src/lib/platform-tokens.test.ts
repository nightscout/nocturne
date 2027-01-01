import { describe, expect, it } from "vitest";
import { withoutPlatformTokens } from "./platform-tokens.js";

describe("withoutPlatformTokens", () => {
  it.each([
    ["/webhooks/1100/s3cret-t_k.n/messages/@original", "/webhooks/1100/{token}/messages/@original"],
    ["/webhooks/1100/s3cret?wait=true", "/webhooks/1100/{token}?wait=true"],
    [
      "https://discord.com/api/webhooks/1100/s3cret",
      "https://discord.com/api/webhooks/1100/{token}",
    ],
    ["/api/v10/interactions/1100/s3cret/callback", "/api/v10/interactions/1100/{token}/callback"],
    [
      "https://hooks.slack.com/actions/T0A/21/s3cret",
      "https://hooks.slack.com/actions/T0A/21/{token}",
    ],
    ["/commands/E0A/21/s3cret", "/commands/E0A/21/{token}"],
    ["/services/T0A/B0B/s3cret", "/services/T0A/B0B/{token}"],
    ["/bot123456:s3cret/sendMessage", "/{token}/sendMessage"],
    ["/file/bot123456%3As3cret/photos/1.jpg", "/file/{token}/photos/1.jpg"],
  ])("keeps the rest of %s", (address, shown) => {
    expect(withoutPlatformTokens(address)).toBe(shown);
    expect(withoutPlatformTokens(`PATCH "${address}" (${address}) and ${address} failed`)).toBe(
      `PATCH "${shown}" (${shown}) and ${shown} failed`
    );
  });

  it.each([
    "/channels/1100/messages/2200/threads",
    "/webhooks/1100",
    "/api/v4/webhooks/telegram",
    "/services/status/today/all",
    "/bots/123456",
  ])("leaves %s as it is", (address) => {
    expect(withoutPlatformTokens(address)).toBe(address);
  });
});
