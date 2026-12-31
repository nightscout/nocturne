import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { tick } from "svelte";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { WrappedLinkKind, WrappedSlideKind, type WrappedLinkDto } from "@nocturne/api-client";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { formatMediumDate } from "#lib/utils/formatting.js";

const state = vi.hoisted(() => ({
  links: [] as WrappedLinkDto[],
  deleted: [] as unknown[],
  copied: [] as string[],
  /** How many times the section read the list. */
  reads: 0,
  error: undefined as unknown,
}));

vi.mock("#lib/api/generated/wrappedLinks.generated.remote.js", () => ({
  getLinks: () => {
    state.reads++;
    return remoteQuery(() => (state.error ? undefined : { links: state.links }), {
      error: () => state.error,
      refresh: () => void (state.error = undefined),
    });
  },
  deleteLink: remoteCommand((id) => {
    state.deleted.push(id);
    state.links = state.links.map((l) =>
      l.id === id ? { ...l, url: undefined, revokedAt: "2026-12-05T00:00:00Z" } : l
    );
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
  endsOn: "2027-02-01",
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
const gone: WrappedLinkDto = {
  ...card,
  id: "gone-link",
  url: undefined,
  revokedAt: "2026-12-03T00:00:00Z",
};

const section = () => page.getByTestId("wrapped-links");
const row = (name: string) => section().getByRole("listitem").filter({ hasText: name });

beforeEach(() => {
  state.links = [story, card, gone];
  state.deleted = [];
  state.reads = 0;
  state.error = undefined;
  pageState.data = { effectivePermissions: ["sharing.manage"] };
  Object.defineProperty(navigator, "clipboard", {
    value: { writeText: async (text: string) => void state.copied.push(text) },
    configurable: true,
  });
  state.copied = [];
});

describe("WrappedLinksSection", () => {
  it("lists each link with its kind, slide, dates and maker", async () => {
    await render(WrappedLinksSection);

    await expect
      .element(section().getByRole("heading", { name: "Year in review links" }))
      .toBeVisible();
    await expect.element(row("Your 2026 in review")).toMatchTextContent("Full story");
    await expect.element(row("Your 2026 in review")).toMatchTextContent(/Made on .+ by Alex/);
    await expect.element(row("Your 2026 in review")).toMatchTextContent(/Stops working on/);
    await expect.element(row("Your readings, 2026").first()).toMatchTextContent("Image");
    expect(section().getByRole("listitem").elements()).toHaveLength(3);
  });

  it("offers to read the links again after a failure", async () => {
    state.error = new Error("no answer");
    await render(WrappedLinksSection);
    const note = section().getByText("Could not load the year in review links.");
    await expect.element(note).toBeVisible();

    await section().getByRole("button", { name: "Try again" }).click();

    await expect.element(row("Your 2026 in review")).toBeVisible();
    expect(note.elements()).toHaveLength(0);
  });

  it("copies a link that works", async () => {
    await render(WrappedLinksSection);

    await row("Your 2026 in review").getByRole("button", { name: "Copy link" }).click();

    expect(state.copied).toEqual([story.url]);
  });

  it("shows a deleted link as deleted, with nothing to copy or delete", async () => {
    state.links = [gone];
    await render(WrappedLinksSection);

    const deleted = row("Your readings, 2026");
    await expect.element(deleted).toMatchTextContent("Deleted");
    await expect
      .element(deleted.getByRole("button", { name: "Copy link" }))
      .not.toBeInTheDocument();
    await expect
      .element(deleted.getByRole("button", { name: "Delete link" }))
      .not.toBeInTheDocument();
  });

  it("deletes a link after it says that other sites can keep their copy of its image", async () => {
    await render(WrappedLinksSection);

    await row("Your 2026 in review").getByRole("button", { name: "Delete link" }).click();
    const confirm = page.getByRole("alertdialog");
    await expect
      .element(confirm)
      .toMatchTextContent(
        "Delete this link? The link stops working within 10 minutes. Sites where people posted the link can keep showing their copy of the image."
      );
    expect(state.deleted).toEqual([]);

    await confirm.getByRole("button", { name: "Delete link" }).click();

    expect(state.deleted).toEqual(["story-link"]);
  });

  it("shows the day a link stops working in the site's time zone, not the viewer's", async () => {
    state.links = [{ ...story, expiresAt: "2027-01-31T13:00:00Z", endsOn: "2027-02-01" }];
    await render(WrappedLinksSection);

    await expect
      .element(row("Your 2026 in review"))
      .toMatchTextContent(`Stops working on ${formatMediumDate(new Date(2027, 1, 1))}`);
  });

  it("shows the earlier day a link stops working when its maker's access ends sooner", async () => {
    state.links = [{ ...story, expiresAt: "2027-01-09T13:00:00Z", endsOn: "2027-01-10" }];
    await render(WrappedLinksSection);

    await expect
      .element(row("Your 2026 in review"))
      .toMatchTextContent(`Stops working on ${formatMediumDate(new Date(2027, 0, 10))}`);
  });

  it("shows a link that reached its end as ended on that day, not as deleted", async () => {
    state.links = [
      {
        ...gone,
        revokedAt: "2027-01-31T13:00:00Z",
        expiresAt: "2027-01-31T13:00:00Z",
        expired: true,
      },
    ];
    await render(WrappedLinksSection);

    const ended = row("Your readings, 2026");
    await expect
      .element(ended)
      .toMatchTextContent(`Ended on ${formatMediumDate(new Date(2027, 1, 1))}`);
    await expect.element(ended).not.toMatchTextContent("Deleted");
    await expect
      .element(ended.getByRole("button", { name: "Delete link" }))
      .not.toBeInTheDocument();
  });

  it("shows nothing when there are no links", async () => {
    state.links = [];
    await render(WrappedLinksSection);
    await vi.waitFor(() => expect(state.reads).toBeGreaterThan(0));
    await tick();

    expect(section().elements()).toHaveLength(0);
  });

  it("neither reads nor shows the links without the permission to manage sharing, or for the demo's visitor", async () => {
    pageState.data = { effectivePermissions: ["members.invite"] };
    const view = await render(WrappedLinksSection);
    await tick();
    expect(section().elements()).toHaveLength(0);
    view.unmount();

    pageState.data = { effectivePermissions: ["sharing.manage"], refusedAsDemoSubject: true };
    await render(WrappedLinksSection);
    await tick();
    expect(section().elements()).toHaveLength(0);
    expect(state.reads).toBe(0);
  });

  it("asks a session someone else started to sign in again, and reads nothing", async () => {
    await render(WrappedLinksSection, { signInRequired: true });

    await expect
      .element(section().getByTestId("sign-in-gate"))
      .toMatchTextContent("Sign in again to see the year in review links.");
    expect(section().getByRole("listitem").elements()).toHaveLength(0);
    expect(state.reads).toBe(0);
  });
});
