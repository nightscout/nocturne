import type { Page } from "@playwright/test";
import { expect } from "./fixtures.ts";

const SESSION_COOKIE = ".Nocturne.AccessToken";

/** Whether the browser holds a session that it sends to the host of `origin`. */
export async function hasSession(page: Page, origin: string): Promise<boolean> {
  const host = new URL(origin).hostname;
  // Playwright also lists a parent host's cookies for `origin`. A browser sends those only when they
  // name a domain, which Playwright marks with a leading dot.
  return (await page.context().cookies(origin)).some(
    (c) => c.name === SESSION_COOKIE && c.value !== "" && (c.domain === host || c.domain.startsWith(".")),
  );
}

/** Whether the web server's next answer to the remote function `name` sets the session cookie. */
async function answerSetsSession(page: Page, name: string): Promise<boolean> {
  const response = await page.waitForResponse(
    (r) => r.request().method() === "POST" && new URL(r.url()).pathname.endsWith(`/${name}`),
  );
  expect(response.ok(), `${name} answered HTTP ${response.status()}`).toBe(true);
  return (await response.headersArray()).some(
    (h) => h.name.toLowerCase() === "set-cookie" && new RegExp(`^${SESSION_COOKIE.replaceAll(".", "\\.")}=[^;]`).test(h.value),
  );
}

/**
 * Runs `act`, which starts a passkey ceremony, and says which of its two steps signed the person in:
 * the one that asks for the passkey (`options`) or the one that hands it over (`complete`).
 */
export async function ceremony(page: Page, steps: { options: string; complete: string }, act: () => Promise<void>) {
  const [options, complete] = await Promise.all([
    answerSetsSession(page, steps.options),
    answerSetsSession(page, steps.complete),
    act(),
  ]);
  return { signedInBy: complete ? "complete" : options ? "options" : "neither" };
}

/** Fills in the form that makes an account with a passkey, and submits it. */
export async function createAccount(page: Page, person: { name: string; username: string }): Promise<void> {
  await page.getByLabel("Display name").fill(person.name);
  await page.getByLabel("Username").fill(person.username);
  await page.getByRole("button", { name: "Create account with passkey", exact: true }).click();
}

/** Reads the recovery codes on screen, says they are written down, and goes on. */
export async function saveRecoveryCodes(page: Page, continueLabel: string): Promise<void> {
  const codes = page.locator("code");
  await expect(codes).toHaveCount(8);
  const shown = (await codes.allInnerTexts()).map((code) => code.trim());
  expect(new Set(shown).size).toBe(8);

  const goOn = page.getByRole("button", { name: continueLabel, exact: true });
  await expect(goOn).toBeDisabled();
  await page.getByRole("checkbox", { name: "I wrote down my recovery codes" }).click();
  await goOn.click();
  await expect(page.getByText(shown[0]!, { exact: true })).toHaveCount(0);
}

/** Opens the user menu that carries the person's name and picks `item`. */
export async function chooseFromUserMenu(page: Page, person: string, item: string): Promise<void> {
  const menu = page.locator('[data-slot="sidebar-footer"]').getByRole("button", { name: person });
  const choice = page.getByRole("menuitem", { name: item, exact: true });
  // Two things can undo a click on the menu: a page that is not hydrated yet, and a first-visit tip,
  // which covers the page and closes the menu when it opens.
  await expect(async () => {
    const tip = page.getByTestId("coach-backdrop");
    if (await tip.isVisible()) {
      await page.locator(".coach-popover__close").click({ timeout: 2_000 });
      await expect(tip).toBeHidden({ timeout: 1_000 });
    }
    if (!(await choice.isVisible())) await menu.click({ timeout: 2_000 });
    await choice.click({ timeout: 2_000 });
  }).toPass({ timeout: 30_000 });
}

/** Signs out from the user menu and waits for the sign-in page. */
export async function signOut(page: Page, person: string, origin: string): Promise<void> {
  await chooseFromUserMenu(page, person, "Sign out");
  await expect(page.getByTestId("passkey-sign-in")).toBeVisible();
  expect(await hasSession(page, origin)).toBe(false);
}

/** Signs in from the sign-in page with the passkey the page's authenticator holds. */
export async function signInWithPasskey(page: Page): Promise<void> {
  const { signedInBy } = await ceremony(
    page,
    { options: "discoverableLoginOptions", complete: "loginComplete" },
    () => page.getByTestId("passkey-sign-in").click(),
  );
  expect(signedInBy).toBe("complete");
}
