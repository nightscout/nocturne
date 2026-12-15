<script lang="ts">
    import { Button } from "@nocturne/ui/ui/button";
    import { SITE_PLACEHOLDER } from "./site-address.js";
    import { docsSite } from "./site.svelte.js";
</script>

<!-- Says where the domain in a page's addresses comes from. Markdown cannot name the placeholder
     itself, because rehype-reader-site.js would swap it. -->
<p class="text-sm text-muted-foreground">
    {#if docsSite.host}
        The addresses and commands on this page use your domain, <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded"
            >{docsSite.host}</code
        >. To use a different domain,
        <Button variant="link" size="inline" onclick={() => docsSite.focus()}
            >change it in the docs menu</Button
        >.
    {:else}
        Replace <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">{SITE_PLACEHOLDER}</code>
        with your Nocturne domain, or
        <Button variant="link" size="inline" onclick={() => docsSite.focus()}
            >enter your domain in the docs menu</Button
        > to put it in this page.
    {/if}
</p>
