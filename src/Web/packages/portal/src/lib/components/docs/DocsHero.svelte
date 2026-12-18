<script lang="ts">
    import { prefersReducedMotion } from "svelte/motion";
    import { Artwork, artworkAspect, getEngineHost } from "water-ui";
    import type { DocsHero } from "#lib/data/docs-artwork.js";
    import { heroPaintWhenDue } from "./hero-paint.js";

    interface Props {
        hero: DocsHero;
        class?: string;
    }

    let { hero, class: className = "" }: Props = $props();

    let frame: HTMLDivElement | undefined = $state();
    // Unset on the server and through hydration, which reserve the box and draw nothing.
    let due = $state(false);

    $effect(() => {
        if (due || !frame) return;
        return heroPaintWhenDue(frame, () => (due = true), {
            engine: getEngineHost(),
            reducedMotion: prefersReducedMotion.current,
        });
    });
</script>

<!-- The box holds the artwork's aspect before anything is drawn, so nothing moves when it paints. -->
<div
    bind:this={frame}
    data-docs-hero
    class="aspect-(--docs-hero-aspect) {className}"
    style:--docs-hero-aspect={artworkAspect(hero.artwork)}
>
    {#if due}
        <Artwork
            artwork={hero.artwork}
            palette={hero.palette}
            motion="auto"
            autoplay="once"
            class="size-full"
        />
    {/if}
</div>
