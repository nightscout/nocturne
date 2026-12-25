import { describe, it, expect } from "vitest";
import { parseFrontmatter, buildManifest, listedPosts } from "./manifest.ts";
import type { BlogPostMeta } from "./types.ts";
import { toSvx } from "../editor/markdown.ts";

describe("parseFrontmatter", () => {
  it("parses valid frontmatter from svx content", () => {
    const content = `---
title: Test Post
slug: test-post
date: 2026-04-12
tags: [announcement, release]
category: news
author: Rhys
summary: A test post
---

# Content here`;

    const meta = parseFrontmatter(content, "test-post.svx");
    expect(meta).toEqual({
      title: "Test Post",
      slug: "test-post",
      date: "2026-04-12",
      tags: ["announcement", "release"],
      category: "news",
      author: "Rhys",
      summary: "A test post",
      image: undefined,
      draft: undefined,
      unlisted: undefined,
    });
  });

  it("returns null for content without frontmatter", () => {
    const meta = parseFrontmatter("# Just a heading", "no-front.svx");
    expect(meta).toBeNull();
  });

  // A post authored on Windows arrives with CRLF. The delimiter pattern only accepted a
  // bare newline, so such a post parsed as having no frontmatter, dropped out of the
  // manifest and was never built — silently, with both check and build still passing, so
  // only the live 404 revealed it.
  it("parses frontmatter with CRLF line endings", () => {
    const content = [
      "---",
      "title: Windows Post",
      "slug: windows-post",
      "date: 2026-04-12",
      "tags: [announcement, release]",
      "category: news",
      "author: Rhys",
      "summary: Authored with CRLF",
      "draft: true",
      "---",
      "",
      "# Content here",
    ].join("\r\n");

    const meta = parseFrontmatter(content, "windows-post.svx");

    expect(meta).toEqual({
      title: "Windows Post",
      slug: "windows-post",
      date: "2026-04-12",
      tags: ["announcement", "release"],
      category: "news",
      author: "Rhys",
      summary: "Authored with CRLF",
      image: undefined,
      draft: true,
    });
  });

  // Covers the parts a trailing trim() alone would not: the last entry of an inline array,
  // and a boolean matched by exact value.
  it("leaves no carriage returns in values parsed from CRLF content", () => {
    const content = [
      "---",
      "title: Trailing CR",
      "slug: trailing-cr",
      "date: 2026-04-12",
      "tags: [one, two]",
      "category: news",
      "author: Rhys",
      "summary: No stray carriage returns",
      "draft: true",
      "---",
      "# Body",
    ].join("\r\n");

    const meta = parseFrontmatter(content, "trailing-cr.svx");

    expect(meta?.tags).toEqual(["one", "two"]);
    expect(meta?.draft).toBe(true);
    expect(JSON.stringify(meta)).not.toContain("\\r");
  });

  it("handles optional image and draft fields", () => {
    const content = `---
title: Draft Post
slug: draft-post
date: 2026-04-12
tags: []
category: dev
author: Rhys
summary: A draft
image: /blog/draft.png
draft: true
---`;

    const meta = parseFrontmatter(content, "draft-post.svx");
    expect(meta?.image).toBe("/blog/draft.png");
    expect(meta?.draft).toBe(true);
  });

  it("parses the unlisted flag", () => {
    const content = `---
title: Unlisted Post
slug: unlisted-post
date: 2026-04-12
tags: []
category: dev
author: Rhys
summary: Circulating for review
unlisted: true
---`;

    expect(parseFrontmatter(content, "unlisted-post.svx")?.unlisted).toBe(true);
  });
});

describe("parseFrontmatter with generated frontmatter", () => {
  it("reads hostile values back unchanged", () => {
    const title = 'Release: "the big one" #12\n--- done\\';
    const tags = ["plain", "has, comma", 'say "hi"'];
    const content = toSvx(
      { title, slug: "p", date: "2026-04-13", tags, summary: "It's: here" },
      "Body"
    );

    const meta = parseFrontmatter(content, "p.svx");
    expect(meta?.title).toBe(title);
    expect(meta?.tags).toEqual(tags);
    expect(meta?.summary).toBe("It's: here");
  });

  it("reads an unquoted array item holding a lone quote as before", () => {
    const meta = parseFrontmatter('---\ntags: [5" screen, other]\n---\nBody', "p.svx");
    expect(meta?.tags).toEqual(['5" screen', "other"]);
  });

  it("reads an existing unquoted post block as before", () => {
    const content = `---
title: Coming from Nightscout
slug: coming-from-nightscout
date: 2026-04-13
author: Rhys
category: nightscout
tags: []
summary: Setting up your Nocturne instance to be like Nightscout
image:
draft: true
---
<p>Body</p>`;

    expect(parseFrontmatter(content, "coming-from-nightscout.svx")).toEqual({
      title: "Coming from Nightscout",
      slug: "coming-from-nightscout",
      date: "2026-04-13",
      tags: [],
      category: "nightscout",
      author: "Rhys",
      summary: "Setting up your Nocturne instance to be like Nightscout",
      image: undefined,
      draft: true,
      unlisted: undefined,
    });
  });
});

describe("listedPosts", () => {
  it("drops unlisted posts and keeps everything else", () => {
    const posts = [
      makeMeta({ slug: "public" }),
      makeMeta({ slug: "hidden", unlisted: true }),
      makeMeta({ slug: "explicitly-listed", unlisted: false }),
    ];
    expect(listedPosts(posts).map((p) => p.slug)).toEqual(["public", "explicitly-listed"]);
  });
});

describe("buildManifest", () => {
  it("sorts posts by date descending", () => {
    const posts = [
      makeMeta({ slug: "old", date: "2026-01-01" }),
      makeMeta({ slug: "new", date: "2026-04-12" }),
      makeMeta({ slug: "mid", date: "2026-02-15" }),
    ];
    const manifest = buildManifest(posts, false);
    expect(manifest.posts.map((p) => p.slug)).toEqual(["new", "mid", "old"]);
  });

  it("excludes drafts in production mode", () => {
    const posts = [
      makeMeta({ slug: "published", draft: false }),
      makeMeta({ slug: "draft", draft: true }),
    ];
    const manifest = buildManifest(posts, true);
    expect(manifest.posts).toHaveLength(1);
    expect(manifest.posts[0].slug).toBe("published");
  });

  it("includes drafts in dev mode", () => {
    const posts = [
      makeMeta({ slug: "published", draft: false }),
      makeMeta({ slug: "draft", draft: true }),
    ];
    const manifest = buildManifest(posts, false);
    expect(manifest.posts).toHaveLength(2);
  });

  it("collects unique tags and categories", () => {
    const posts = [
      makeMeta({ tags: ["a", "b"], category: "news" }),
      makeMeta({ tags: ["b", "c"], category: "dev" }),
    ];
    const manifest = buildManifest(posts, false);
    expect(manifest.tags).toEqual(["a", "b", "c"]);
    expect(manifest.categories).toEqual(["dev", "news"]);
  });

  it("keeps unlisted posts in production so their page still builds", () => {
    const posts = [makeMeta({ slug: "published" }), makeMeta({ slug: "hidden", unlisted: true })];
    const manifest = buildManifest(posts, true);
    expect(manifest.posts.map((p) => p.slug).sort()).toEqual(["hidden", "published"]);
  });

  it("does not let an unlisted post widen the tag or category lists", () => {
    const posts = [
      makeMeta({ tags: ["a"], category: "news" }),
      makeMeta({ tags: ["secret"], category: "skunkworks", unlisted: true }),
    ];
    const manifest = buildManifest(posts, true);
    expect(manifest.tags).toEqual(["a"]);
    expect(manifest.categories).toEqual(["news"]);
  });
});

function makeMeta(overrides: Partial<BlogPostMeta> = {}): BlogPostMeta {
  return {
    title: "Test",
    slug: "test",
    date: "2026-01-01",
    tags: [],
    category: "general",
    author: "Test",
    summary: "Test summary",
    ...overrides,
  };
}
