<script lang="ts">
    import Maximize2 from "@lucide/svelte/icons/maximize-2";
    import Tag from "@lucide/svelte/icons/tag";
    import { Button } from "@nocturne/ui/ui/button";
    import { Toggle } from "@nocturne/ui/ui/toggle";
    import { syncedAsset } from "#lib/synced-asset.js";
    import manifest from "@nocturne/screenshots/manifest.json";
    import type { Manifest, Theme } from "@nocturne/screenshots";
    import ScreenshotCallouts, { type ScreenshotCallout } from "./ScreenshotCallouts.svelte";
    import ScreenshotInspector from "./ScreenshotInspector.svelte";
    import ScreenshotLegend from "./ScreenshotLegend.svelte";
    import { trueSize } from "./screenshot-view.js";

    interface Props {
        id: string;
        callouts?: { anchor: string; label: string }[];
        class?: string;
    }

    let { id, callouts = [], class: className = "" }: Props = $props();

    const themes: Theme[] = ["light", "dark"];
    const themeClass: Record<Theme, string> = { light: "block dark:hidden", dark: "hidden dark:block" };
    const entries: Manifest = manifest;

    // A stale id or anchor throws rather than degrading, so a capture that dropped
    // the screenshot fails the prerendered build instead of shipping a broken page.
    const entry = $derived.by(() => {
        const found = entries[id];
        if (!found) {
            throw new Error(
                `Screenshot "${id}" is not in the screenshots manifest. Declare it in @nocturne/screenshots and re-run the capture, or correct the id.`,
            );
        }
        return found;
    });

    const chips = $derived(
        callouts.map(({ anchor, label }, index): ScreenshotCallout => {
            const box = entry.anchors?.[anchor];
            if (!box) {
                const declared = Object.keys(entry.anchors ?? {});
                throw new Error(
                    `Screenshot "${id}" has no anchor "${anchor}". Declared anchors: ${declared.join(", ") || "none"}.`,
                );
            }
            // Either variant serves as the frame: capture rejects an anchored
            // entry whose variants differ in size or in any anchor box.
            const frame = entry.variants.light;
            return {
                label,
                number: index + 1,
                anchor: {
                    x: (box.x / frame.width) * 100,
                    y: (box.y / frame.height) * 100,
                    width: (box.width / frame.width) * 100,
                    height: (box.height / frame.height) * 100,
                },
            };
        }),
    );

    // Never shown larger than the screen showed it, so a control keeps its real size beside the
    // text that describes it. The wider variant sets the limit when a theme renders wider.
    const size = $derived(
        trueSize(
            {
                width: Math.max(entry.variants.light.width, entry.variants.dark.width),
                height: Math.max(entry.variants.light.height, entry.variants.dark.height),
            },
            entry.scale,
        ),
    );

    const images = $derived(
        themes.map((theme) => ({
            src: syncedAsset(`screenshots/${entry.variants[theme].file}`),
            themeClass: themeClass[theme],
        })),
    );

    let inspecting = $state(false);
    let showCallouts = $state(true);
    let legend = $state(false);
</script>

<!-- The cap sits on an inner box: the docs layout caps each child of the article, and the more
     specific rule there would beat one set on the figure. -->
<figure class="not-prose my-6 {className}">
    <div class="mx-auto max-w-(--true-width)" style:--true-width="{size.width}px">
        <div class="relative rounded-lg bg-muted/30 ring-1 ring-border/60">
            {#each themes as theme (theme)}
                {@const variant = entry.variants[theme]}
                <img
                    src={syncedAsset(`screenshots/${variant.file}`)}
                    alt={entry.alt}
                    width={variant.width / entry.scale}
                    height={variant.height / entry.scale}
                    loading="lazy"
                    decoding="async"
                    class="h-auto w-full rounded-lg {themeClass[theme]}"
                />
            {/each}

            {#if showCallouts}
                <ScreenshotCallouts callouts={chips} detailSources={images.map((image) => image.src)} bind:legend />
            {/if}

            <!-- The image itself opens the inspector for a pointer; the Enlarge button under it is the
                 same action for a keyboard or a screen reader, which this one would only repeat. -->
            <Button
                variant="overlay"
                tabindex={-1}
                aria-hidden="true"
                class="absolute inset-0 size-auto cursor-zoom-in"
                onclick={() => (inspecting = true)}
            />
        </div>

        {#if showCallouts && legend}
            <ScreenshotLegend callouts={chips} class="mt-2" />
        {/if}

        <div class="mt-1.5 flex justify-end gap-1 text-muted-foreground">
            {#if chips.length > 0}
                <Toggle size="xs" bind:pressed={showCallouts}>
                    <Tag aria-hidden="true" />
                    Labels
                </Toggle>
            {/if}
            <Button variant="ghost" size="xs" aria-haspopup="dialog" onclick={() => (inspecting = true)}>
                <Maximize2 aria-hidden="true" />
                Enlarge
            </Button>
        </div>
    </div>
</figure>

<ScreenshotInspector
    bind:open={inspecting}
    bind:showCallouts
    alt={entry.alt}
    {images}
    {size}
    callouts={chips}
/>
