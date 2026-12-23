<script lang="ts">
    import { untrack } from "svelte";
    import { page } from "$app/state";
    import Rocket from "@lucide/svelte/icons/rocket";
    import Download from "@lucide/svelte/icons/download";
    import Cloud from "@lucide/svelte/icons/cloud";
    import Settings from "@lucide/svelte/icons/settings";
    import Shield from "@lucide/svelte/icons/shield";
    import Share2 from "@lucide/svelte/icons/share-2";
    import Bell from "@lucide/svelte/icons/bell";
    import Bot from "@lucide/svelte/icons/bot";
    import Code2 from "@lucide/svelte/icons/code-xml";
    import KeyRound from "@lucide/svelte/icons/key-round";
    import Activity from "@lucide/svelte/icons/activity";
    import LayoutGrid from "@lucide/svelte/icons/layout-grid";
    import Puzzle from "@lucide/svelte/icons/puzzle";
    import Watch from "@lucide/svelte/icons/watch";
    import Package from "@lucide/svelte/icons/package";
    import Sparkles from "@lucide/svelte/icons/sparkles";
    import Utensils from "@lucide/svelte/icons/utensils";
    import ChartLine from "@lucide/svelte/icons/chart-line";
    import Timer from "@lucide/svelte/icons/timer";
    import HeartPulse from "@lucide/svelte/icons/heart-pulse";
    import ChevronRight from "@lucide/svelte/icons/chevron-right";
    import { DOCS_NAV_SECTIONS, type DocsSectionId } from "#lib/data/docs-nav.js";
    import { track } from "#lib/analytics.js";

    // Exhaustive by type: a new section in docs-nav.ts will not compile until it has an icon.
    const ICONS: Record<DocsSectionId, typeof Rocket> = {
        "getting-started": Rocket,
        "managed-service": Cloud,
        installation: Download,
        authentication: Shield,
        sharing: Share2,
        food: Utensils,
        reports: ChartLine,
        trackers: Timer,
        alerts: Bell,
        bots: Bot,
        "data-sources": HeartPulse,
        configuration: Settings,
        observability: Activity,
        "windows-widget": LayoutGrid,
        "browser-extension": Puzzle,
        pebble: Watch,
        "connecting-apps": KeyRound,
        sdks: Package,
        "ai-skills": Sparkles,
        "api-reference": Code2,
    };

    const isActive = (href: string) => {
        return page.url.pathname === href;
    };

    const currentSection = $derived(
        DOCS_NAV_SECTIONS.find((section) => section.items.some((item) => isActive(item.href)))?.id,
    );

    // Sections start closed, except the one that holds the current page. A section the reader
    // opens or closes stays that way until they toggle it again.
    let toggled = $state<Partial<Record<DocsSectionId, boolean>>>({});
    const isOpen = (id: DocsSectionId) => toggled[id] ?? id === currentSection;

    // Going to a page opens its section, also one the reader closed before.
    $effect(() => {
        const id = currentSection;
        if (id) untrack(() => delete toggled[id]);
    });

    function toggle(event: MouseEvent, id: DocsSectionId) {
        // The state sets `open`; without JavaScript the summary toggles the section itself.
        event.preventDefault();
        toggled[id] = !isOpen(id);
    }
</script>

<nav class="space-y-1">
    {#each DOCS_NAV_SECTIONS as section (section.id)}
        {@const Icon = ICONS[section.id]}
        <details class="group" open={isOpen(section.id)}>
            <summary
                class="flex cursor-pointer list-none items-center gap-2 rounded-md py-1.5 text-sm font-semibold text-foreground hover:text-primary [&::-webkit-details-marker]:hidden"
                onclick={(event) => toggle(event, section.id)}
            >
                <Icon class="w-4 h-4" />
                <span class="flex-1">{section.title}</span>
                <ChevronRight class="size-4 text-muted-foreground transition-transform group-open:rotate-90" aria-hidden="true" />
            </summary>
            <ul class="space-y-1 ml-6 mt-1 mb-3">
                {#each section.items as item (item.href)}
                    <li>
                        <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- item.href is a ResolvedPathname from docs-nav.ts, checked against the route manifest -->
                        <a href={item.href}
                            onclick={() => track("Docs Nav", { section: section.id })}
                            class="flex items-center gap-2 py-1.5 text-sm transition-colors {isActive(item.href)
                                ? 'text-primary font-medium'
                                : 'text-muted-foreground hover:text-foreground'}"
                        >
                            {#if isActive(item.href)}
                                <ChevronRight class="w-3 h-3" />
                            {/if}
                            {item.label}
                        </a>
                    </li>
                {/each}
            </ul>
        </details>
    {/each}
</nav>
