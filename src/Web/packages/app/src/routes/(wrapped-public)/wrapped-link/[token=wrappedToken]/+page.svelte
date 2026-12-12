<!-- A public year-in-review link: the story played read-only, or one card with its words. -->
<script lang="ts">
  import { WrappedLinkKind } from "@nocturne/api-client";
  import { cardText } from "#lib/components/wrapped/share/card-text.svelte.js";
  import PublicCard from "#lib/components/wrapped/public/PublicCard.svelte";
  import PublicStory from "#lib/components/wrapped/public/PublicStory.svelte";
  import { storyOfCard } from "#lib/components/wrapped/public/public-link.js";
  import {
    cardPassage,
    publicTitle,
    storyDescription,
    viewerLabel,
  } from "#lib/components/wrapped/public/public-text.svelte.js";
  import type { PageProps } from "./$types";

  let { data }: PageProps = $props();

  const link = $derived(data.link);
  const title = $derived(publicTitle(link.year));
  const description = $derived(
    link.kind === WrappedLinkKind.Card
      ? cardPassage(cardText(link.card.slide, storyOfCard(link.card)))
      : storyDescription()
  );
</script>

<svelte:head>
  <title>{title}</title>
  <meta name="robots" content="noindex, nofollow, noarchive" />
  <meta property="og:type" content="website" />
  <meta property="og:title" content={title} />
  <meta property="og:description" content={description} />
  <meta property="og:url" content={data.pageUrl} />
  <meta property="og:image" content={data.previewUrl} />
  <meta property="og:image:type" content="image/png" />
  <meta property="og:image:width" content="1200" />
  <meta property="og:image:height" content="630" />
  <meta property="og:image:alt" content={description} />
  <meta name="twitter:card" content="summary_large_image" />
  <meta name="twitter:title" content={title} />
  <meta name="twitter:description" content={description} />
  <meta name="twitter:image" content={data.previewUrl} />
</svelte:head>

{#if link.kind === WrappedLinkKind.Story}
  <PublicStory story={link.story} referralLink={link.referralLink} title={viewerLabel()} />
{:else}
  <PublicCard
    src="/{data.token}/card.png"
    alt={description}
    label={viewerLabel()}
    referralLink={link.referralLink}
  />
{/if}
