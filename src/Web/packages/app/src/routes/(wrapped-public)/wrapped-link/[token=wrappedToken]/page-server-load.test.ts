import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { error, isHttpError } from "@sveltejs/kit";
import {
  WrappedLinkKind,
  WrappedSlideKind,
  type WrappedPublicLink,
  type WrappedSlide,
} from "@nocturne/api-client";

const getPublicLink = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/generated/wrappedPublics.generated.remote.js", () => ({ getPublicLink }));

const { load } = await import("./+page.server");

const TOKEN = "0123456789abcdef";
const slides = [
  { kind: WrappedSlideKind.Cover },
  { kind: WrappedSlideKind.Coda },
] as WrappedSlide[];
const story: WrappedPublicLink = {
  kind: WrappedLinkKind.Story,
  formatVersion: 1,
  year: 2026,
  story: { year: 2026, slides },
};

function run(answer: () => Promise<WrappedPublicLink>, proto = "https") {
  getPublicLink.mockReset();
  getPublicLink.mockImplementation(answer);
  const setHeaders = vi.fn();
  const event = {
    params: { token: TOKEN },
    request: new Request(`http://web/${TOKEN}`, {
      headers: {
        "x-forwarded-host": "wrapped.nocturne.run:@evil.test",
        "x-forwarded-proto": proto,
      },
    }),
    setHeaders,
  };
  const result = (load as unknown as (e: typeof event) => Promise<Record<string, unknown>>)(event);
  return { result, getPublicLink, setHeaders };
}

async function status(promise: Promise<unknown>): Promise<number | undefined> {
  try {
    await promise;
  } catch (err) {
    if (isHttpError(err)) return err.status;
    throw err;
  }
  return undefined;
}

function captured(fn: () => never): unknown {
  try {
    fn();
  } catch (err) {
    return err;
  }
  throw new Error("expected a throw");
}

beforeEach(() => vi.stubEnv("BASE_DOMAIN", "nocturne.run"));
afterEach(() => vi.unstubAllEnvs());

describe("the public link page load", () => {
  it("returns the snapshot with absolute addresses built from the base domain, not the forwarded host", async () => {
    const { result, getPublicLink } = run(async () => story);
    const data = await result;

    expect(getPublicLink).toHaveBeenCalledWith(TOKEN);
    expect(data).toMatchObject({
      token: TOKEN,
      link: { kind: WrappedLinkKind.Story, year: 2026 },
      pageUrl: `https://wrapped.nocturne.run/${TOKEN}`,
      previewUrl: `https://wrapped.nocturne.run/${TOKEN}/preview.png`,
    });
  });

  it("takes the scheme from BASE_SCHEME, never from the forwarded proto", async () => {
    expect(await run(async () => story, "http").result).toMatchObject({
      pageUrl: `https://wrapped.nocturne.run/${TOKEN}`,
    });

    vi.stubEnv("BASE_SCHEME", "http");
    expect(await run(async () => story, "https").result).toMatchObject({
      pageUrl: `http://wrapped.nocturne.run/${TOKEN}`,
      previewUrl: `http://wrapped.nocturne.run/${TOKEN}/preview.png`,
    });
  });

  it("is cached briefly in public, kept out of search and sends no referrer", async () => {
    const { result, setHeaders } = run(async () => story);
    await result;

    expect(setHeaders).toHaveBeenCalledWith({
      "cache-control": "public, max-age=60",
      "x-robots-tag": "noindex, nofollow, noarchive",
      "referrer-policy": "no-referrer",
    });
  });

  it("shows a link the API does not know as not found, and caches nothing", async () => {
    const { result, setHeaders } = run(() =>
      Promise.reject(captured(() => error(404, "Not found")))
    );
    expect(await status(result)).toBe(404);
    expect(setHeaders).not.toHaveBeenCalled();
  });

  it("shows a snapshot of a version it cannot read as not found", async () => {
    const { result } = run(async () => ({ ...story, formatVersion: 7 }));
    expect(await status(result)).toBe(404);
  });

  it("lets another failure through to the error page", async () => {
    const failure = captured(() => error(503, "Unavailable"));
    const { result } = run(() => Promise.reject(failure));
    await expect(result).rejects.toBe(failure);
  });
});
