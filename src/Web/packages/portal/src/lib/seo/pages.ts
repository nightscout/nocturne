/**
 * What search engines and link previews are told about each page. Docs pages come from the sidebar
 * data, so a new docs page needs no entry here.
 */
import { listedPosts } from "@nocturne/cms/blog/manifest";
import type { BlogPostMeta } from "@nocturne/cms/blog/types";
import { DOCS_NAV_SECTIONS, DOCS_PAGES_OUTSIDE_NAV } from "#lib/data/docs-nav.js";
import { SETUP_GUIDE_LISTED } from "#lib/data/setup-guide-launch.js";
import type { Video } from "#lib/data/videos.js";

export type SitePage = {
  /** The path below the site's base, with no trailing slash except on the home page. */
  path: string;
  /** The page's own name, without the site's. */
  heading: string;
  /** The whole `<title>`. */
  title: string;
  description: string;
  /** The docs section the page is in, unless the page is that section's overview. */
  section?: { title: string; path?: string };
  /** `tool` pages are reachable but stay out of the sitemap; `unlisted` ones out of search too. */
  kind: "home" | "page" | "docs" | "video" | "post" | "tool" | "unlisted";
  /** The day a blog post is dated. */
  date?: string;
  /** The own preview image of a blog post or a video, used in place of a generated card. */
  image?: string;
  /** What the page of a video shows (`watch-pages.ts`). */
  video?: Video;
};

const HOME: SitePage = {
  path: "/",
  heading: "Open-source diabetes dashboard",
  title: "Nocturne: open-source diabetes dashboard, Nightscout API compatible",
  description:
    "Open-source, self-hosted diabetes dashboard that serves the Nightscout API (V1 to V3), so your Nightscout apps keep working. Reports, alerts and sharing.",
  kind: "home",
};

const TOP_LEVEL: Pick<SitePage, "path" | "heading" | "description" | "kind">[] = [
  {
    path: "/features",
    heading: "Features",
    description:
      "What Nocturne does: CGM and pump connectors, rule-based alerts, clinical reports, passkey sign-in, sharing, and the Nightscout API for the apps you use now.",
    kind: "page",
  },
  {
    path: "/demo",
    heading: "Live demo",
    description:
      "Try Nocturne in your browser with made-up data. Open the dashboard of one person with diabetes, or the view of a clinic that follows eleven people at once.",
    kind: "page",
  },
  {
    path: "/faq",
    heading: "FAQ",
    description:
      "Answers about Nocturne: how it compares to Nightscout, what it costs, the server it needs, how to move your Nightscout data, and which of your apps still work.",
    kind: "page",
  },
  {
    path: "/roadmap",
    heading: "Roadmap",
    description:
      "The development milestones of Nocturne, live from GitHub. See the work in progress, what comes next, and what is already in the open-source diabetes dashboard.",
    kind: "page",
  },
  {
    path: "/changelog",
    heading: "Changelog",
    description:
      "The release notes of Nocturne, live from GitHub. See the new features, improvements and fixes in each version of the open-source, self-hosted dashboard.",
    kind: "page",
  },
  {
    path: "/blog",
    heading: "Blog",
    description:
      "News, guides and announcements from the people who build Nocturne, the open-source diabetes dashboard that works with the apps you already use for Nightscout.",
    kind: "page",
  },
  {
    path: "/get-involved",
    heading: "Get involved",
    description:
      "Help Nocturne: translate the app, answer questions, improve the docs, write code or donate. The project is open source, and community volunteers build it.",
    kind: "page",
  },
  {
    path: "/privacy",
    heading: "What this site counts",
    description:
      "See what the website of Nocturne counts about your visit, what it never counts, and turn the count off for your browser. It has no cookies or names of people.",
    kind: "page",
  },
  {
    path: "/docs/setup-guide",
    heading: "Your setup guide",
    description:
      "Tell the guide which sensor, pump and apps you use. It makes a plan to set up Nocturne and shows one step at a time, for new people and for Nightscout users.",
    kind: SETUP_GUIDE_LISTED ? "docs" : "unlisted",
  },
  {
    path: "/studio",
    heading: "Studio",
    description:
      "Write and preview a post for the Nocturne blog in your browser, then propose it to the project as a pull request on GitHub, with no tools to install at all.",
    kind: "unlisted",
  },
];

function docsTitle(heading: string, section?: string): string {
  return [heading, section, "Nocturne docs"].filter(Boolean).join(" · ");
}

const DOCS_PAGES: SitePage[] = [
  ...DOCS_NAV_SECTIONS.flatMap((section) => {
    const pages = section.items.map((item) => ({ ...item, heading: item.title ?? item.label }));
    const overview = pages.find((page) => page.heading === section.title);
    return pages.map(({ href, heading, description }): SitePage => {
      const isOverview = href === overview?.href || href === "/docs";
      return {
        path: href,
        heading,
        title: docsTitle(heading, isOverview ? undefined : section.title),
        description,
        section: isOverview ? undefined : { title: section.title, path: overview?.href },
        // The sidebar also links the API reference, which is an app and not an article.
        kind: href.startsWith("/docs") ? "docs" : "tool",
      };
    });
  }),
  ...DOCS_PAGES_OUTSIDE_NAV.map(({ href, title, description }): SitePage => ({
    path: href,
    heading: title,
    title: docsTitle(title),
    description,
    kind: "docs",
  })),
];

/** Every page of the site but the blog posts and the pages of the videos (`watch-pages.ts`). */
export const SITE_PAGES: SitePage[] = [
  HOME,
  ...TOP_LEVEL.map((page) => ({ ...page, title: `${page.heading} · Nocturne` })),
  ...DOCS_PAGES,
];

const BY_PATH = new Map(SITE_PAGES.map((page) => [page.path, page]));

export function postPage(post: BlogPostMeta): SitePage {
  return {
    path: `/blog/${post.slug}`,
    heading: post.title,
    title: `${post.title} · Nocturne blog`,
    description: post.summary,
    kind: post.unlisted ? "unlisted" : "post",
    date: post.date,
    image: post.image,
  };
}

/** The page at `path`, or undefined where the site has none (its 404 page). */
export function sitePage(path: string, posts: BlogPostMeta[]): SitePage | undefined {
  const post = posts.find(({ slug }) => path === `/blog/${slug}`);
  if (post) return postPage(post);
  const page = BY_PATH.get(path);
  // An index with nothing in it stays out of search until a post is published.
  return page?.path === "/blog" && listedPosts(posts).length === 0
    ? { ...page, kind: "unlisted" }
    : page;
}

/** The one address search engines are told to use for a page. */
export function canonicalUrl(site: string, path: string): string {
  return `${site}${path}`;
}
