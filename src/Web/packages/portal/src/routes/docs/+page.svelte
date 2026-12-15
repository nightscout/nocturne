<script lang="ts">
    import { resolve } from "$app/paths";
    import { ArtworkHero, ConfirmationBackground } from "water-ui";
    import Content from "../../content/docs/index.svx";
    import SupportNocturne from "#lib/components/docs/SupportNocturne.svelte";
    import ArrowRight from "@lucide/svelte/icons/arrow-right";
    import { DOCS_HERO } from "#lib/data/docs-artwork.js";
    import HostingPicker from "#lib/components/docs/hosting/HostingPicker.svelte";
    import { hosting, type Hosting } from "#lib/components/docs/hosting/hosting.svelte.js";

    const hero = DOCS_HERO[""];

    // A guide with no `hosting` applies to both.
    const GUIDES: { href: string; title: string; desc: string; hosting?: Hosting }[] = [
        {
            href: resolve("/docs/getting-started"),
            title: "Quick start",
            desc: "Get up and running with Nocturne in just a few minutes.",
        },
        {
            href: resolve("/docs/managed-service"),
            title: "Managed service",
            desc: "Providers that run Nocturne for you. Sign up and get your own site, with no server to look after.",
            hosting: "managed",
        },
        {
            href: resolve("/docs/installation"),
            title: "Installation guide",
            desc: "Step-by-step guides for deploying Nocturne with the install script, Docker Compose, Portainer, and more.",
            hosting: "self-host",
        },
        {
            href: resolve("/docs/[...slug]", { slug: "configuration" }),
            title: "Configuration guide",
            desc: "The environment variables of your instance: domain, database, secrets, telemetry, and chat bots.",
            hosting: "self-host",
        },
        {
            href: resolve("/scalar"),
            title: "API reference",
            desc: "Interactive API documentation powered by Scalar. Explore endpoints, test requests, and integrate with Nocturne.",
        },
    ];
</script>

<div class="max-w-3xl">
    <ArtworkHero
        artwork={hero.artwork}
        palette={hero.palette}
        motion="auto"
        autoplay="once"
        size={400}
        wrap={hero.wrap ?? true}
    />
    <Content />

    <HostingPicker />

    <ul class="not-prose m-0 p-0 list-none border-t border-border">
        {#each GUIDES.filter((guide) => hosting.shows(guide.hosting)) as guide (guide.href)}
            <li class="border-b border-border">
                <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- guide.href is resolve()d in GUIDES -->
                <a href={guide.href} class="group flex items-start gap-4 py-5 no-underline text-inherit">
                    <div class="flex-1">
                        <h2 class="text-lg font-semibold text-foreground m-0 mb-1 group-hover:underline underline-offset-4">
                            {guide.title}
                        </h2>
                        <p class="text-sm text-muted-foreground m-0">{guide.desc}</p>
                    </div>
                    <ArrowRight class="size-5 mt-1 text-muted-foreground group-hover:text-foreground transition-colors" aria-hidden="true" />
                </a>
            </li>
        {/each}
    </ul>

    <SupportNocturne />

    <p class="mt-12 text-sm text-muted-foreground">
        The documentation is still growing. If a guide you need is missing,
        check back soon or contribute one on GitHub.
    </p>

    <div
        class="relative mt-4 h-8 w-24 overflow-hidden sm:h-10 sm:w-[120px] dark:hidden"
        aria-hidden="true"
    >
        <ConfirmationBackground palette="moss" motion="auto" autoplay="once" />
    </div>
</div>
