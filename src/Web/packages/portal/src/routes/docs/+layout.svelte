<script lang="ts">
    import { Key } from "@nocturne/ui/keys";
    import DocsSidebar from "#lib/components/DocsSidebar.svelte";
    import DocsScrollDepth from "#lib/components/docs/DocsScrollDepth.svelte";
    import DocsReadTime from "#lib/components/docs/DocsReadTime.svelte";
    import DocsInstallSteps from "#lib/components/docs/DocsInstallSteps.svelte";
    import DocsFeedback from "#lib/components/docs/DocsFeedback.svelte";
    import DocsHero from "#lib/components/docs/DocsHero.svelte";
    import { DOCS_HERO } from "#lib/data/docs-artwork.js";
    import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
    import { docsMenu } from "#lib/components/docs/site/site.svelte.js";
    import { page } from "$app/state";
    import { Button } from "@nocturne/ui/ui/button";
    import Menu from "@lucide/svelte/icons/menu";
    import X from "@lucide/svelte/icons/x";

    let { children } = $props();

    // The catch-all names its page in the slug; every other docs route is its own page.
    const slug = $derived(page.params.slug ?? page.route.id?.replace(/^\/docs\/?/, "") ?? "");
    const hero = $derived(DOCS_HERO[slug]);
</script>

<DocsScrollDepth />
<DocsReadTime />
<DocsInstallSteps />

<div class="container mx-auto px-4 py-8">
    <div class="flex gap-8">
        <div class="lg:hidden fixed bottom-4 right-4 z-50">
            <!-- eslint-disable-next-line shadcn/no-restyle -- the site's only floating action button, pinned over the page on narrow screens -->
            <Button class="rounded-full shadow-lg"
                variant="default"
                size="icon"
                onclick={() => (docsMenu.open = !docsMenu.open)}
            >
                {#if docsMenu.open}
                    <X class="w-5 h-5" />
                {:else}
                    <Menu class="w-5 h-5" />
                {/if}
            </Button>
        </div>

        {#if docsMenu.open}
            <div
                class="fixed inset-0 bg-background/80 backdrop-blur-sm z-40 lg:hidden"
                onclick={() => (docsMenu.open = false)}
                onkeydown={(e) => e.key === Key.Escape && (docsMenu.open = false)}
                role="button"
                tabindex="0"
            ></div>
        {/if}

        <aside
            class="fixed lg:sticky top-0 left-0 z-50 lg:z-0 h-screen lg:h-auto w-64 shrink-0
                   bg-background lg:bg-transparent border-r lg:border-0 border-border/40
                   overflow-y-auto lg:overflow-visible
                   transform transition-transform duration-200 ease-in-out
                   {docsMenu.open ? 'translate-x-0' : '-translate-x-full'} lg:translate-x-0
                   pt-16 lg:pt-0 px-4 lg:px-0 pb-8 lg:pb-0"
        >
            <!-- Cap the sticky sidebar to the viewport and let the nav scroll on its own,
                 so a nav taller than the screen no longer requires scrolling the
                 article to the bottom before its lower entries become reachable. The
                 feedback prompt stays pinned under it. -->
            <div class="lg:sticky lg:top-24 lg:max-h-[calc(100vh-7rem)] lg:flex lg:flex-col">
                <DocsSiteField class="shrink-0 mb-6 border-b border-border/40 pb-5" />
                <div class="lg:min-h-0 lg:overflow-y-auto">
                    <DocsSidebar />
                </div>
                {#key page.url.pathname}
                    <DocsFeedback class="hidden lg:block shrink-0 mt-6 border-t border-border/40 pt-4" />
                {/key}
            </div>
        </aside>

        <div class="flex-1 min-w-0 docs-main">
            <div class:docs-page--hero={!!hero}>
                {#if hero}
                    {#key slug}
                        <DocsHero {hero} />
                    {/key}
                {/if}
                <article class="prose prose-neutral dark:prose-invert max-w-none">
                    {@render children()}
                </article>
            </div>
            <!-- Keyed so each page asks afresh; the layout survives navigation between pages.
                 Below lg the sidebar is a drawer, so the prompt sits under the article. -->
            {#key page.url.pathname}
                <DocsFeedback class="lg:hidden mt-12 border-t border-border/40 pt-6" />
            {/key}
        </div>
    </div>
</div>

<style>
    /* Markdown tables can hold long, unbreakable strings (callback URLs, paths).
       Let them scroll horizontally on narrow screens instead of forcing the
       whole page to overflow. */
    article.prose :global(table) {
        display: block;
        max-width: 100%;
        overflow-x: auto;
    }

    /* The hero takes a column of its own beside the article where the main column has room for
       both, and sits above the article where it does not, so it never covers or clips the text. */
    .docs-main {
        container-type: inline-size;
    }

    .docs-page--hero > :global([data-docs-hero]) {
        width: min(100%, 10rem);
        margin: 0 auto 1.5rem;
    }

    @container (min-width: 48rem) {
        .docs-page--hero {
            display: grid;
            grid-template-columns: minmax(36rem, 48rem) minmax(10rem, 25rem);
            column-gap: 2rem;
            align-items: start;
        }

        .docs-page--hero > article {
            grid-row: 1;
            grid-column: 1;
        }

        .docs-page--hero > :global([data-docs-hero]) {
            grid-row: 1;
            grid-column: 2;
            width: 100%;
            margin: 0;
        }
    }

    /* An inline URL or token has no break opportunity and would push the page sideways on a phone. */
    article.prose :global(:not(pre) > code) {
        overflow-wrap: anywhere;
    }

    /* Typography wraps inline code in literal backticks; the code tint already marks it. */
    article.prose :global(code::before),
    article.prose :global(code::after) {
        content: none;
    }
</style>
