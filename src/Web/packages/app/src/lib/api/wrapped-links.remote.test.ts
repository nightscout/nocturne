import { beforeEach, describe, expect, it, vi } from "vitest";
import { isHttpError } from "@sveltejs/kit";
import { WrappedLinkKind, WrappedSlideKind, type WrappedLinkDto } from "@nocturne/api-client";

const api = vi.hoisted(() => ({
  createStoryLink: vi.fn(),
  createCardLink: vi.fn(),
  refreshed: 0,
}));

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({ locals: { apiClient: { wrappedLinks: api } } }),
  form: (_schema: unknown, fn: unknown) => fn,
}));

vi.mock("#lib/api/generated/wrappedLinks.generated.remote.js", () => ({
  getLinks: () => ({
    refresh: async () => {
      api.refreshed++;
    },
  }),
}));

const { createWrappedLink } = await import("./wrapped-links.remote");
const { linkNotMade } = await import("./remote-messages.svelte");

type Input = { kind: string; year: string; slideKind?: string; card?: File; preview?: File };
const create = createWrappedLink as unknown as (data: Input) => Promise<WrappedLinkDto>;

const png = (name: string) =>
  new File([new Uint8Array([137, 80, 78, 71])], name, { type: "image/png" });
const link: WrappedLinkDto = {
  id: "l",
  kind: WrappedLinkKind.Card,
  year: 2026,
  url: "https://wrapped.nocturne.test/T",
};

/** The HttpError a create rejects with. */
async function refusal(data: Input) {
  try {
    await create(data);
  } catch (thrown) {
    if (isHttpError(thrown)) return thrown;
    throw thrown;
  }
  throw new Error("the create did not refuse");
}

beforeEach(() => {
  api.createStoryLink.mockReset().mockResolvedValue(link);
  api.createCardLink.mockReset().mockResolvedValue(link);
  api.refreshed = 0;
});

describe("createWrappedLink", () => {
  it("makes a card link with the year, the slide and both images, then refreshes the list", async () => {
    expect(
      await create({
        kind: "card",
        year: "2026",
        slideKind: WrappedSlideKind.Kit,
        card: png("a.png"),
        preview: png("b.png"),
      })
    ).toBe(link);

    const [year, slideKind, card, preview] = api.createCardLink.mock.calls[0]!;
    expect([year, slideKind]).toEqual([2026, WrappedSlideKind.Kit]);
    expect(card.fileName).toBe("card.png");
    expect(preview.fileName).toBe("preview.png");
    expect(card.data).toBeInstanceOf(File);
    expect(api.createStoryLink).not.toHaveBeenCalled();
    expect(api.refreshed).toBe(1);
  });

  it("makes a story link without a slide", async () => {
    await create({ kind: "story", year: "2026", card: png("a.png"), preview: png("b.png") });

    expect(api.createStoryLink.mock.calls[0]![0]).toBe(2026);
    expect(api.createCardLink).not.toHaveBeenCalled();
  });

  it.each([
    { kind: "card", year: "2026", slideKind: "notAKind" },
    { kind: "card", year: "2026" },
    { kind: "page", year: "2026" },
    { kind: "story", year: "twenty" },
  ])("refuses %j before it calls the API", async (fields) => {
    const thrown = await refusal({ ...fields, card: png("a.png"), preview: png("b.png") });

    expect(thrown.status).toBe(400);
    expect(api.createCardLink).not.toHaveBeenCalled();
    expect(api.createStoryLink).not.toHaveBeenCalled();
  });

  it("refuses a create with an image missing", async () => {
    expect((await refusal({ kind: "story", year: "2026", card: png("a.png") })).status).toBe(400);
  });

  it("forwards the problem's status and code", async () => {
    api.createCardLink.mockRejectedValue({
      status: 409,
      title: "Conflict",
      detail: "Too many links.",
      code: "wrapped_too_many_links",
    });

    const thrown = await refusal({
      kind: "card",
      year: "2026",
      slideKind: WrappedSlideKind.Kit,
      card: png("a.png"),
      preview: png("b.png"),
    });

    expect(thrown.status).toBe(409);
    expect(thrown.body).toMatchObject({
      message: "Too many links.",
      code: "wrapped_too_many_links",
    });
    expect(api.refreshed).toBe(0);
  });

  it("forwards a refused image as a 400 with its code", async () => {
    api.createStoryLink.mockRejectedValue({
      status: 400,
      detail: "Not a PNG.",
      code: "wrapped_invalid_image",
    });

    const thrown = await refusal({
      kind: "story",
      year: "2026",
      card: png("a.png"),
      preview: png("b.png"),
    });

    expect(thrown.status).toBe(400);
    expect(thrown.body).toMatchObject({ code: "wrapped_invalid_image" });
  });

  it("reads a request over the server's size limit as refused images", async () => {
    api.createStoryLink.mockRejectedValue({ status: 413, title: "Payload Too Large" });

    const thrown = await refusal({
      kind: "story",
      year: "2026",
      card: png("a.png"),
      preview: png("b.png"),
    });

    expect(thrown.status).toBe(413);
    expect(thrown.body).toMatchObject({ code: "wrapped_invalid_image" });
  });

  it("does not pass on what a server error said", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    api.createStoryLink.mockRejectedValue({ status: 500, detail: "NullReferenceException at ..." });

    const thrown = await refusal({
      kind: "story",
      year: "2026",
      card: png("a.png"),
      preview: png("b.png"),
    });

    expect(thrown.status).toBe(500);
    expect(thrown.body.message).toBe(linkNotMade());
  });
});
