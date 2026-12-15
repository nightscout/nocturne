<script lang="ts">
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
        "connecting-apps": KeyRound,
        sdks: Package,
        "ai-skills": Sparkles,
        "api-reference": Code2,
    };

    const isActive = (href: string) => {
        return page.url.pathname === href;
    };
</script>

<nav class="space-y-6">
    {#each DOCS_NAV_SECTIONS as section (section.id)}
        {@const Icon = ICONS[section.id]}
        <div>
            <div class="flex items-center gap-2 text-sm font-semibold text-foreground mb-2">
                <Icon class="w-4 h-4" />
                {section.title}
            </div>
            <ul class="space-y-1 ml-6">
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
        </div>
    {/each}
</nav>
