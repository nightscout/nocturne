<script lang="ts">
    import Content from "../../../content/docs/getting-started.svx";
    import { Button } from "@nocturne/ui/ui/button";
    import ArrowRight from "@lucide/svelte/icons/arrow-right";
    import { hosting } from "#lib/components/docs/hosting/hosting.svelte.js";
</script>

<div class="max-w-3xl">
    <Content />

    <div class="mt-12 flex flex-wrap gap-4 not-prose">
        {#if hosting.shows("managed")}
            <Button href="/docs/managed-service" variant="outline">
                Managed service providers
                <ArrowRight class="w-4 h-4" />
            </Button>
        {/if}
        {#if hosting.shows("self-host")}
            <Button href="/docs/installation" variant="outline">
                Full installation guide
                <ArrowRight class="w-4 h-4" />
            </Button>
        {/if}
    </div>
</div>
