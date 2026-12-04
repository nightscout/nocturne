import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { WrappedLinkKind, WrappedSlideKind, type WrappedLinkDto } from "@nocturne/api-client";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const state = vi.hoisted(() => ({
  links: [] as WrappedLinkDto[],
  deleted: [] as unknown[],
  copied: [] as string[],
}));

vi.mock("#lib/api/generated/wrappedLinks.generated.remote.js", () => ({
  getLinks: () => remoteQuery(() => ({ links: state.links })),
  deleteLink: remoteCommand((id) => {
    state.deleted.push(id);
    state.links = state.links.map((l) => (l.id === id ? { ...l, url: undefined, revokedAt: "2026-12-05T00:00:00Z" } : l));
  }),
}));

import WrappedLinksSection from "./WrappedLinksSection.svelte";

const story: WrappedLinkDto = {
  id: "story-link",
  kind: WrappedLinkKind.Story,
  year: 2026,
  final: false,
  url: "https://wrapped.nocturne.test/STORYSTORYSTORY2",
  createdAt: "2026-12-04T01:00:00Z",
  expiresAt: "2027-02-01T00:00:00Z",
  createdByName: "Alex",
  hasReferral: false,
};
const card: WrappedLinkDto = {
  ...story,
  id: "card-link",
  kind: WrappedLinkKind.Card,
  slideKind: WrappedSlideKind.Readings,
  url: "https://wrapped.nocturne.test/CARDCARDCARDCAR2",
  createdByName: undefined,
};
const gone: WrappedLinkDto = { ...card, id: "gone-link", url: undefined, revokedAt: "2026-12-03T00:00:00Z" };

const section = () => page.getByTestId("wrapped-links");
const row = (name: string) => section().getByRole("listitem").filter({ hasText: name });

beforeEach(() => {
  state.links = [story, card, gone];
  state.deleted = [];
  pageState.data = { effectivePermissions: ["sharing.manage"] };
  Object.defineProperty(navigator, "clipboard", {
    value: { writeText: async (text: string) => void state.copied.push(text) },
    configurable: true,
  });
  state.copied = [];
});

describe("WrappedLinksSection", () => {
  it("lists each link with its kind, slide, dates and maker", async () => {
    render(WrappedLinksSection);

    await expect.element(section().getByRole("heading", { name: "Year in review links" })).toBeVisible();
    await expect.element(row("Your 2026 in review")).toHaveTextContent("Full story");
    await expect.element(row("Your 2026 in review")).toHaveTextContent(/Made on .+ by Alex/);
    await expect.element(row("Your 2026 in review")).toHaveTextContent(/Stops working on/);
    await expect.element(row("Your readings, 2026").first()).toHaveTextContent("Image");
    expect(section().getByRole("listitem").elements()).toHaveLength(3);
  });

  it("copies a link that works", async () => {
    render(WrappedLinksSection);

    await row("Your 2026 in review").getByRole("button", { name: "Copy link" }).click();

    expect(state.copied).toEqual([story.url]);
  });

  it("shows a deleted link as deleted, with nothing to copy or delete", async () => {
    state.links = [gone];
    render(WrappedLinksSection);

    const deleted = row("Your readings, 2026");
    await expect.element(deleted).toHaveTextContent("Deleted");
    await expect.element(deleted.getByRole("button", { name: "Copy link" })).not.toBeInTheDocument();
    await expect.element(deleted.getByRole("button", { name: "Delete link" })).not.toBeInTheDocument();
  });

  it("deletes a link after it says how long other sites can keep its images", async () => {
    render(WrappedLinksSection);

    await row("Your 2026 in review").getByRole("button", { name: "Delete link" }).click();
    const confirm = page.getByRole("alertdialog");
    await expect
      .element(confirm)
      .toHaveTextContent("Delete this link? The link stops working now. Images that other sites keep can show for up to 10 minutes.");
    expect(state.deleted).toEqual([]);

    await confirm.getByRole("button", { name: "Delete link" }).click();

    expect(state.deleted).toEqual(["story-link"]);
  });

  it("shows nothing when there are no links", async () => {
    state.links = [];
    render(WrappedLinksSection);

    await expect.element(section()).not.toBeInTheDocument();
  });

  it("shows nothing without the permission to manage sharing, or on a session someone else started", async () => {
    pageState.data = { effectivePermissions: ["members.invite"] };
    const view = render(WrappedLinksSection);
    await expect.element(section()).not.toBeInTheDocument();
    view.unmount();

    pageState.data = { effectivePermissions: ["sharing.manage"] };
    render(WrappedLinksSection, { signInRequired: true });
    await expect.element(section()).not.toBeInTheDocument();
  });
});
