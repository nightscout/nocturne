import type { Page } from "@playwright/test";
import { test as base } from "../web/fixtures.ts";

/**
 * Gives the page a platform authenticator that approves every request, and returns what removes it.
 * It belongs to this page, not to the browser context: register and sign in on the same page.
 */
export async function addVirtualAuthenticator(page: Page): Promise<() => Promise<void>> {
  const cdp = await page.context().newCDPSession(page);
  await cdp.send("WebAuthn.enable", { enableUI: false });
  const { authenticatorId } = await cdp.send("WebAuthn.addVirtualAuthenticator", {
    options: {
      protocol: "ctap2",
      transport: "internal",
      hasResidentKey: true,
      hasUserVerification: true,
      isUserVerified: true,
      automaticPresenceSimulation: true,
    },
  });
  return async () => {
    await cdp.send("WebAuthn.removeVirtualAuthenticator", { authenticatorId });
    await cdp.send("WebAuthn.disable");
    await cdp.detach();
  };
}

/** The web specs' `test`, whose page holds a virtual authenticator for as long as the test runs. */
export const test = base.extend<{ virtualAuthenticator: void }>({
  virtualAuthenticator: [
    async ({ page }, use) => {
      const remove = await addVirtualAuthenticator(page);
      await use();
      await remove();
    },
    { auto: true },
  ],
});
