import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { Note } from "@nocturne/api-client";
import { notAvailableText } from "#lib/utils/access-text.svelte.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const server = vi.hoisted(() => ({
  notes: [] as unknown[],
  fails: false,
  asked: [] as { query?: string; limit: number; offset: number }[],
}));

vi.mock("#lib/api/generated/notes.generated.remote.js", () => ({
  search: (asked: { query?: string; limit: number; offset: number }) => {
    server.asked.push(asked);
    if (server.fails) return remoteQuery(() => undefined, { error: () => new Error("down") });
    return remoteQuery(() => {
      const found = (server.notes as Note[]).filter((n) => n.text?.includes(asked.query ?? ""));
      return {
        data: found.slice(asked.offset, asked.offset + asked.limit),
        pagination: { limit: asked.limit, offset: asked.offset, total: found.length },
      };
    });
  },
}));

const viewer = vi.hoisted(() => ({
  url: new URL("http://localhost/notes"),
  data: { user: {}, effectivePermissions: ["*"] as string[] },
}));
vi.mock("$app/state", () => ({ page: viewer }));

import NotesPage from "./+page.svelte";

const at = new Date(2026, 1, 3, 14, 30).getTime();
const note = (n: number, more: Partial<Note> = {}): Note => ({
  id: `note-${n}`,
  mills: at,
  text: `note number ${n}`,
  ...more,
});

describe("the notes page", () => {
  beforeEach(() => {
    server.notes = [];
    server.fails = false;
    server.asked = [];
    viewer.data.effectivePermissions = ["*"];
  });

  it("shows each note with who wrote it, and links it to its day", async () => {
    server.notes = [note(1, { text: "Stressed", author: "Anna" }), note(2)];
    await render(NotesPage);

    await expect.element(page.getByText("Stressed")).toBeVisible();
    await expect.element(page.getByText("Anna")).toBeVisible();
    const days = page.getByRole("listitem").getByRole("link");
    expect(days.elements().map((a) => a.getAttribute("href"))).toEqual([
      "/reports/day-in-review?date=2026-02-03",
      "/reports/day-in-review?date=2026-02-03",
    ]);
  });

  it("links to no day for a viewer who may not open it", async () => {
    server.notes = [note(1)];
    viewer.data.effectivePermissions = ["treatments.read"];
    await render(NotesPage);

    await expect.element(page.getByText("note number 1")).toBeVisible();
    await expect.element(page.getByRole("listitem").getByRole("link")).not.toBeInTheDocument();
  });

  it("pages through all notes, and a search starts at its newest", async () => {
    server.notes = Array.from({ length: 60 }, (_, i) => note(i + 1));
    await render(NotesPage);

    await expect.element(page.getByText("1–50 of 60")).toBeVisible();
    await page.getByRole("button", { name: "Older" }).click();
    await expect.element(page.getByText("51–60 of 60")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Older" })).toBeDisabled();

    await page.getByRole("searchbox", { name: "Search the notes" }).fill(" number 7 ");

    await expect.element(page.getByText("1–1 of 1")).toBeVisible();
    await expect.element(page.getByText("note number 7")).toBeVisible();
    expect(server.asked.at(-1)).toMatchObject({ query: "number 7", offset: 0 });
  });

  it("tells a search that finds nothing from a site with no notes", async () => {
    await render(NotesPage);
    await expect.element(page.getByText("No notes yet")).toBeVisible();

    await page.getByRole("searchbox", { name: "Search the notes" }).fill("salad");

    await expect.element(page.getByText('No notes contain "salad"')).toBeVisible();
  });

  it("tells a member who may not read treatments so, and not to try again", async () => {
    server.fails = true;
    viewer.data.effectivePermissions = ["glucose.read"];
    await render(NotesPage);

    await expect.element(page.getByText(notAvailableText())).toBeVisible();
    await expect.element(page.getByRole("searchbox")).not.toBeInTheDocument();
    await expect.element(page.getByText("Could not load the notes")).not.toBeInTheDocument();
  });

  it("says that the notes could not be loaded", async () => {
    server.fails = true;
    await render(NotesPage);

    await expect.element(page.getByText("Could not load the notes")).toBeVisible();
  });
});
