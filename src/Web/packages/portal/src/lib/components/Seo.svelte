<script lang="ts">
  import manifest from "virtual:blog-manifest";
  import { page } from "$app/state";
  import { SITE_URL } from "#lib/config.js";
  import { canonicalUrl, sitePage, type SitePage } from "#lib/seo/pages.js";
  import { SOCIAL_IMAGE_SIZE, socialImage } from "#lib/seo/social-image.js";
  import { structuredData } from "#lib/seo/structured-data.js";

  // From the route and not the address, which can carry a base path or a trailing slash.
  const params = $derived<Record<string, string | undefined>>(page.params);
  const path = $derived(
    page.route.id?.replace(/\[(?:\.\.\.)?(\w+)\]/g, (_, name: string) => params[name] ?? "")
  );
  /** The page of a video brings its own, as only its `load` can read the docs (`watch-pages.ts`). */
  const own = $derived<SitePage | undefined>(page.data.sitePage);
  const current = $derived(
    own ?? (path === undefined ? undefined : sitePage(path, manifest.posts))
  );
</script>

<svelte:head>
  {#if current && page.status < 400}
    {@const url = canonicalUrl(SITE_URL, current.path)}
    {@const image = socialImage(current)}
    <title>{current.title}</title>
    <meta name="description" content={current.description} />
    <link rel="canonical" href={url} />
    {#if current.kind === "unlisted"}
      <meta name="robots" content="noindex" />
    {/if}
    <meta property="og:site_name" content="Nocturne" />
    <meta
      property="og:type"
      content={current.kind === "docs" || current.kind === "post" ? "article" : "website"}
    />
    <meta property="og:title" content={current.title} />
    <meta property="og:description" content={current.description} />
    <meta property="og:url" content={url} />
    <meta property="og:image" content={new URL(image.path, SITE_URL).href} />
    {#if image.alt}
      <meta property="og:image:width" content={String(SOCIAL_IMAGE_SIZE.width)} />
      <meta property="og:image:height" content={String(SOCIAL_IMAGE_SIZE.height)} />
      <meta property="og:image:alt" content={image.alt} />
    {/if}
    <meta name="twitter:card" content="summary_large_image" />
    <!-- eslint-disable-next-line svelte/no-at-html-tags -- built from this site's own data, with `<` escaped; a script element's text cannot be templated -->
    {@html structuredData(SITE_URL, current)}
  {:else}
    <title>Page not found · Nocturne</title>
    <meta name="robots" content="noindex" />
  {/if}
</svelte:head>
