<script lang="ts" module>
    import type { Box } from "./callout-layout.js";

    export interface ScreenshotCallout {
        number: number;
        label: string;
        /** The element the callout names, as percentages of the screenshot's width and height. */
        anchor: Box;
    }
</script>

<script lang="ts">
    import { placeBeside, placeMarkers } from "./callout-layout.js";
    import { loadThemedDetailMap, type DetailMap } from "./detail-map.js";

    interface Props {
        callouts: ScreenshotCallout[];
        /** The screenshot the chips are drawn over, in each theme, read for where a chip hides the least. */
        detailSources: string[];
        /**
         * Set when the labelled chips do not fit beside their anchors at the size the screenshot
         * is shown, and only numbered markers are drawn. The labels then belong in a legend outside
         * the screenshot.
         */
        legend?: boolean;
    }

    let { callouts, detailSources, legend = $bindable(false) }: Props = $props();

    const MARKER = { width: 20, height: 20 };

    let frameWidth = $state(0);
    let frameHeight = $state(0);
    let chipWidths = $state<number[]>([]);
    let chipHeights = $state<number[]>([]);

    // Undefined while the screenshot is read, null when it could not be, which places the chips
    // by their order of sides alone.
    let detail = $state<DetailMap | null | undefined>(undefined);

    $effect(() => {
        let current = true;
        detail = undefined;
        void loadThemedDetailMap(detailSources).then((map) => {
            if (current) detail = map;
        });
        return () => {
            current = false;
        };
    });

    const layout = $derived.by(() => {
        const frame = { width: frameWidth, height: frameHeight };
        const measured = callouts.every((_, i) => chipWidths[i] > 0 && chipHeights[i] > 0);
        if (frame.width === 0 || frame.height === 0 || !measured || detail === undefined) return null;
        const map = detail;
        const anchors = callouts.map(({ anchor }) => ({
            x: (anchor.x / 100) * frame.width,
            y: (anchor.y / 100) * frame.height,
            width: (anchor.width / 100) * frame.width,
            height: (anchor.height / 100) * frame.height,
        }));
        const hidden = map
            ? (box: Box) =>
                  map.at(box.x / frame.width, box.y / frame.height, box.width / frame.width, box.height / frame.height)
            : undefined;
        const chips = placeBeside(
            frame,
            anchors,
            callouts.map((_, i) => ({ width: chipWidths[i], height: chipHeights[i] })),
            hidden,
        );
        return chips
            ? { markers: false, boxes: chips }
            : { markers: true, boxes: placeMarkers(frame, anchors, MARKER, hidden) };
    });

    $effect(() => {
        const markers = layout?.markers ?? false;
        if (legend !== markers) legend = markers;
    });
</script>

<div
    class="pointer-events-none absolute inset-0"
    aria-hidden="true"
    bind:clientWidth={frameWidth}
    bind:clientHeight={frameHeight}
>
    {#each callouts as callout, i (callout.number)}
        {@const box = layout?.boxes[i]}
        <!-- Always laid out, hidden while it does not fit, so its size is known for the next fit. -->
        <span
            class={[
                "absolute left-(--chip-left) top-(--chip-top) flex items-center gap-1.5 whitespace-nowrap rounded-full border border-border/60 bg-background/90 px-2 py-1 text-xs font-medium shadow-sm backdrop-blur-sm",
                (!box || layout?.markers) && "invisible",
            ]}
            style:--chip-left="{layout?.markers ? 0 : (box?.x ?? 0)}px"
            style:--chip-top="{layout?.markers ? 0 : (box?.y ?? 0)}px"
            bind:offsetWidth={chipWidths[i]}
            bind:offsetHeight={chipHeights[i]}
        >
            <span
                class="flex size-4 shrink-0 items-center justify-center rounded-full bg-primary text-2xs font-semibold text-primary-foreground"
            >
                {callout.number}
            </span>
            {callout.label}
        </span>
        {#if layout?.markers && box}
            <span
                class="absolute left-(--chip-left) top-(--chip-top) flex size-5 items-center justify-center rounded-full bg-primary text-2xs font-semibold text-primary-foreground shadow-sm ring-2 ring-background"
                style:--chip-left="{box.x}px"
                style:--chip-top="{box.y}px"
            >
                {callout.number}
            </span>
        {/if}
    {/each}
</div>
