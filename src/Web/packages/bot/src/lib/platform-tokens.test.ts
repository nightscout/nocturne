import { describe, expect, it } from "vitest";
import { withoutPlatformTokens } from "./platform-tokens.js";

describe("withoutPlatformTokens", () => {
  it.each([
    ["/webhooks/1100/s3cret-t_k.n/messages/@original", "/webhooks/1100/{token}/messages/@original"],
    ["/webhooks/my-bot/s3cret/messages/@original", "/webhooks/my-bot/{token}/messages/@original"],
    ["/webhooks/1100 /s3cret?wait=true", "/webhooks/1100 /{token}?wait=true"],
    ["/webhooks/1100\n/s3cret?wait=true", "/webhooks/1100\n/{token}?wait=true"],
    ["/webhooks//s3cret?wait=true", "/webhooks//{token}?wait=true"],
    ["/webhooks/1100/s3cret?wait=true", "/webhooks/1100/{token}?wait=true"],
    [
      "https://discord.com/api/webhooks/1100/s3cret",
      "https://discord.com/api/webhooks/1100/{token}",
    ],
    ["/api/v10/interactions/1100/s3cret/callback", "/api/v10/interactions/1100/{token}/callback"],
    [
      "https://hooks.slack.com/actions/T0ABCDEF/21/s3cret",
      "https://hooks.slack.com/actions/T0ABCDEF/21/{token}",
    ],
    ["/commands/E0ABCDEF/21/s3cret", "/commands/E0ABCDEF/21/{token}"],
    ["/services/T0ABCDEF/B0B/s3cret", "/services/T0ABCDEF/B0B/{token}"],
    ["/bot123456:s3cret/sendMessage", "/{token}/sendMessage"],
    ["/file/bot123456%3As3cret/photos/1.jpg", "/file/{token}/photos/1.jpg"],
  ])("keeps the rest of %s", (address, shown) => {
    expect(withoutPlatformTokens(address)).toBe(shown);
    expect(
      withoutPlatformTokens(
        `PATCH "${address}" (${address}), ${address}, status 400; ${address} failed`
      )
    ).toBe(`PATCH "${shown}" (${shown}), ${shown}, status 400; ${shown} failed`);
  });

  it.each(["/webhooks/telegram ", '{"url":"/webhooks/telegram","path":"'])(
    "finds a token after an address that holds none, %s",
    (before) => {
      expect(withoutPlatformTokens(`${before}/webhooks/11/s3cret?wait=true`)).toBe(
        `${before}/webhooks/11/{token}?wait=true`
      );
      expect(withoutPlatformTokens(`${before}/services/T0ABCDEF/B0/s3cret`)).toBe(
        `${before}/services/T0ABCDEF/B0/{token}`
      );
    }
  );

  it.each([
    "/channels/1100/messages/2200/threads",
    "/webhooks/1100",
    "/api/v4/webhooks/telegram",
    "/services/status/today/all",
    "/bots/123456",
    "/app/E2E/src/foo.js:1:2",
    "/app/templates/email/alert.js:1:2",
  ])("leaves %s as it is", (address) => {
    expect(withoutPlatformTokens(address)).toBe(address);
  });
});
