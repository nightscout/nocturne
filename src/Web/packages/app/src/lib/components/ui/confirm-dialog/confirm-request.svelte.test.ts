import { describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { ConfirmRequest, ConfirmRequestDialog } from "./index";

const dialog = () => page.getByRole("alertdialog");
const first = { title: "Delete A?", confirmLabel: "Delete" };

describe("ConfirmRequest", () => {
  it("answers true when the person confirms", async () => {
    const request = new ConfirmRequest();
    await render(ConfirmRequestDialog, { request });

    const answer = request.ask({ ...first, description: "This cannot be undone." });
    await expect.element(dialog()).toMatchTextContent("This cannot be undone.");
    await dialog().getByRole("button", { name: "Delete" }).click();

    expect(await answer).toBe(true);
    await expect.element(dialog()).not.toBeInTheDocument();
  });

  it.each(["Cancel", "Escape"])("answers false on %s", async (way) => {
    const request = new ConfirmRequest();
    await render(ConfirmRequestDialog, { request });

    const answer = request.ask(first);
    await expect.element(dialog()).toBeVisible();
    if (way === "Escape") await userEvent.keyboard("{Escape}");
    else await dialog().getByRole("button", { name: way }).click();

    expect(await answer).toBe(false);
  });

  it("shows a question asked at once after an answer", async () => {
    const request = new ConfirmRequest();
    await render(ConfirmRequestDialog, { request });

    const both = request
      .ask(first)
      .then((yes) => [yes, request.ask({ title: "Continue anyway?", confirmLabel: "Continue" })]);
    await dialog().getByRole("button", { name: "Delete" }).click();
    await expect.element(dialog()).toMatchTextContent("Continue anyway?");
    await dialog().getByRole("button", { name: "Continue" }).click();

    const [yes, second] = await both;
    expect([yes, await second]).toEqual([true, true]);
  });

  it("answers false for a question that another replaces, or whose dialog goes away", async () => {
    const request = new ConfirmRequest();
    const { unmount } = await render(ConfirmRequestDialog, { request });

    const replaced = request.ask(first);
    const left = request.ask({ title: "Delete B?", confirmLabel: "Delete" });
    expect(await replaced).toBe(false);

    await unmount();
    expect(await left).toBe(false);
  });
});
