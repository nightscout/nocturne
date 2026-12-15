<script lang="ts">
    import ExternalLink from "@lucide/svelte/icons/external-link";
    import { page } from "$app/state";
    import { resolve } from "$app/paths";
    import { docsSite } from "../site/site.svelte.js";
    import { docsPageSlug } from "../site/site-address.js";

    interface Props {
        /** A path on the reader's site, with its leading slash. */
        path?: string;
    }

    let { path = "" }: Props = $props();

    const href = $derived(docsSite.url(path, "link", docsPageSlug(page.url.pathname, resolve("/docs"))));
</script>

{#if docsSite.host}
    <!-- @wc-ignore -->
    <a
        {href}
        target="_blank"
        rel="external noopener noreferrer"
        class="inline-flex items-baseline gap-1 font-medium text-primary hover:underline wrap-anywhere"
        >https://{docsSite.host}{path}<ExternalLink class="size-3 self-center" aria-hidden="true" /></a
    >
{:else}
    <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">https://your-domain{path}</code>
{/if}
