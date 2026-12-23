import type { Page } from "@playwright/test";
import { sgvSeries, postEntries } from "../helpers/data.ts";
import { addMember } from "../helpers/tenant.ts";
import { expect, signIn, test } from "./fixtures.ts";

interface Goal {
  field: string;
  value: number;
  state: string;
}

/** Opens the editor, picks the measure of that exact name, sets a goal of at most the value and sends it. */
async function writeGoal(page: Page, measure: string, value: string, submit: string): Promise<void> {
  const editor = page.getByTestId("goal-editor");
  // The first click may come before the page is hydrated, and then does nothing.
  await expect(async () => {
    if (!(await editor.isVisible())) await page.getByTestId("goal-add").click({ timeout: 2_000 });
    await expect(editor).toBeVisible({ timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
  await editor.getByTestId("goal-search").fill(measure);
  await editor.getByTestId("goal-fact").filter({ hasText: new RegExp(`^\\s*${measure}\\b`) }).first().click();
  await expect(editor.getByTestId("goal-measure")).toHaveText(measure);
  await editor.getByRole("radio", { name: "At most" }).click();
  await editor.getByRole("spinbutton", { name: "Value" }).fill(value);
  await editor.getByRole("button", { name: submit, exact: true }).click();
  await expect(editor).toHaveCount(0);
}

const proposal = (page: Page, measure: string) => page.getByTestId("goal-proposal").filter({ hasText: `a goal for ${measure}` });

test("a member proposes goals, an owner accepts one and declines one, sets the next step and retires it", async ({ page, seed, browser }) => {
  test.setTimeout(120_000);
  const tenant = await seed();
  await postEntries(tenant.api, sgvSeries({ count: 96, end: Date.now(), valueAt: (i) => Math.round(140 + 60 * Math.sin(i / 8)) }));
  const caretaker = await addMember(tenant, "caretaker");
  const cells = (on: Page) => on.getByTestId("goal-cell");
  const goals = async () => {
    const { goals } = await tenant.api.ok<{ goals: Goal[] }>("GET", "/api/v4/goals");
    return goals.map(({ field, value, state }) => `${field} ${value} ${state}`).sort();
  };

  await signIn(page, tenant);
  await page.goto(`${tenant.webUrl}/goals`);
  await writeGoal(page, "CV", "36", "Set goal");
  await expect(cells(page)).toHaveCount(1);

  const context = await browser.newContext({ ignoreHTTPSErrors: true });
  const memberPage = await context.newPage();
  await signIn(memberPage, tenant, caretaker);
  await memberPage.goto(`${tenant.webUrl}/goals`);
  await expect(cells(memberPage)).toHaveCount(1);
  await expect(memberPage.getByRole("button", { name: "Retire goal" })).toHaveCount(0);
  await writeGoal(memberPage, "GMI", "7", "Propose goal");
  await writeGoal(memberPage, "SD", "50", "Propose goal");
  await expect(proposal(memberPage, "GMI")).toContainText("Waiting for an owner of this site to answer");
  await expect(proposal(memberPage, "GMI")).toContainText("You proposed");
  await expect(memberPage.getByTestId("goal-proposal-answer")).toHaveCount(0);
  await expect(cells(memberPage)).toHaveCount(1);

  await page.reload();
  // The browser draws the server's chart again once the page is hydrated; a click before that does nothing.
  await expect(page.locator('[data-testid="report-layered-chart"]:not([data-server-size])')).toBeVisible();
  await expect(proposal(page, "GMI")).toContainText(caretaker.username);
  await proposal(page, "GMI").getByRole("button", { name: "Accept" }).click();
  await expect(cells(page)).toHaveCount(2);
  await proposal(page, "SD").getByRole("button", { name: "Decline" }).click();
  await expect(page.getByTestId("goal-proposal")).toHaveCount(0);
  await expect(cells(page)).toHaveCount(2);

  await page.getByRole("tab", { name: /^CV/ }).click();
  await expect(page.getByRole("heading", { name: "CV", exact: true })).toBeVisible();
  // While the page changes from one goal to another, both can have the button.
  await expect(page.getByRole("button", { name: "Set the next step" })).toHaveCount(1);
  await page.getByRole("button", { name: "Set the next step" }).click();
  const editor = page.getByTestId("goal-editor");
  await editor.getByRole("spinbutton", { name: "Value" }).fill("33");
  await editor.getByRole("button", { name: "Set the next step" }).click();
  await expect(editor).toHaveCount(0);
  await expect(page.getByRole("tab", { name: /^CV/ })).toContainText("At most 33%");

  await expect(page.getByRole("button", { name: "Retire goal" })).toHaveCount(1);
  await page.getByRole("button", { name: "Retire goal" }).click();
  await page.getByRole("alertdialog").getByRole("button", { name: "Retire goal" }).click();
  await expect(cells(page)).toHaveCount(1);
  await expect(page.getByRole("button", { name: /^Past goals/ })).toContainText("3");

  await memberPage.reload();
  await expect(cells(memberPage)).toHaveCount(1);
  await expect(memberPage.getByTestId("goal-proposal")).toHaveCount(0);
  expect(await goals()).toEqual(["cv 33 Retired", "cv 36 Retired", "gmi 7 Active", "sd 50 Declined"]);
  await context.close();
});
