<script lang="ts">
    import { Artwork, artworkAspect, type ArtworkPlayer } from "water-ui";
    import type { DocsHero } from "#lib/data/docs-artwork.js";

    interface Props {
        hero: DocsHero;
        class?: string;
    }

    let { hero, class: className = "" }: Props = $props();

    /**
     * `waiting` hides the canvas until its still is drawn and on screen, `painting` spreads the
     * wash over it, and `done` drops the mask. On a cold engine the library draws the baked
     * still with no reveal, so the wash here is the paint-in; a live player paints its own.
     */
    let phase = $state<"waiting" | "painting" | "done">("waiting");
    let drawn = $state(false);
    let visible = $state(false);
    let frame: HTMLDivElement | undefined = $state();

    function onready(player: ArtworkPlayer) {
        if (player.state.mode === "live" && !player.state.finished) phase = "done";
        else drawn = true;
    }

    $effect(() => {
        if (!frame || visible) return;
        const observer = new IntersectionObserver(
            (entries) => {
                if (entries.some((entry) => entry.isIntersecting)) visible = true;
            },
            { threshold: 0.3 },
        );
        observer.observe(frame);
        return () => observer.disconnect();
    });

    $effect(() => {
        if (phase === "waiting" && drawn && visible) phase = "painting";
    });

    function onanimationend(event: AnimationEvent) {
        if (event.animationName.endsWith("docs-hero-wash-c")) phase = "done";
    }
</script>

<!-- The box holds the artwork's aspect before anything is drawn, so nothing moves when it paints. -->
<div
    bind:this={frame}
    class="docs-hero aspect-(--docs-hero-aspect) {className}"
    data-phase={phase}
    style:--docs-hero-aspect={artworkAspect(hero.artwork)}
    {onanimationend}
>
    <Artwork
        artwork={hero.artwork}
        palette={hero.palette}
        motion="auto"
        autoplay="once"
        {onready}
        class="size-full"
    />
</div>

<style>
    @property --docs-hero-wash-a {
        syntax: "<percentage>";
        inherits: false;
        initial-value: 0%;
    }

    @property --docs-hero-wash-b {
        syntax: "<percentage>";
        inherits: false;
        initial-value: 0%;
    }

    @property --docs-hero-wash-c {
        syntax: "<percentage>";
        inherits: false;
        initial-value: 0%;
    }

    /* Three soft-edged blooms that spread from different points and merge, as wet washes do.
       A stop past 100% reaches beyond the farthest corner, so at the end each one covers the
       whole box. */
    .docs-hero[data-phase="waiting"],
    .docs-hero[data-phase="painting"] {
        mask-image:
            radial-gradient(
                circle at 32% 62%,
                #000 calc(var(--docs-hero-wash-a) - 22%),
                transparent var(--docs-hero-wash-a)
            ),
            radial-gradient(
                circle at 70% 30%,
                #000 calc(var(--docs-hero-wash-b) - 22%),
                transparent var(--docs-hero-wash-b)
            ),
            radial-gradient(
                circle at 58% 84%,
                #000 calc(var(--docs-hero-wash-c) - 22%),
                transparent var(--docs-hero-wash-c)
            );
    }

    .docs-hero[data-phase="painting"] {
        animation:
            docs-hero-wash-a 2.2s cubic-bezier(0.45, 0.15, 0.35, 1) both,
            docs-hero-wash-b 2s cubic-bezier(0.45, 0.15, 0.35, 1) 0.35s both,
            docs-hero-wash-c 1.8s cubic-bezier(0.45, 0.15, 0.35, 1) 0.7s both;
    }

    @keyframes docs-hero-wash-a {
        to {
            --docs-hero-wash-a: 130%;
        }
    }

    @keyframes docs-hero-wash-b {
        to {
            --docs-hero-wash-b: 130%;
        }
    }

    @keyframes docs-hero-wash-c {
        to {
            --docs-hero-wash-c: 130%;
        }
    }

    @media (prefers-reduced-motion: reduce) {
        .docs-hero[data-phase] {
            mask-image: none;
            animation: none;
        }
    }
</style>
