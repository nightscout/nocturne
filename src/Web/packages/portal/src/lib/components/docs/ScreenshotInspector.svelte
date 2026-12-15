<script lang="ts">
    import { SvelteMap } from "svelte/reactivity";
    import * as Dialog from "@nocturne/ui/ui/dialog";
    import { Button } from "@nocturne/ui/ui/button";
    import { Toggle } from "@nocturne/ui/ui/toggle";
    import X from "@lucide/svelte/icons/x";
    import ZoomIn from "@lucide/svelte/icons/zoom-in";
    import ZoomOut from "@lucide/svelte/icons/zoom-out";
    import Shrink from "@lucide/svelte/icons/shrink";
    import Tag from "@lucide/svelte/icons/tag";
    import ScreenshotCallouts, { type ScreenshotCallout } from "./ScreenshotCallouts.svelte";
    import ScreenshotLegend from "./ScreenshotLegend.svelte";
    import {
        ARROW_PAN,
        fitZoom,
        MAX_ZOOM,
        MIN_ZOOM,
        panBy,
        zoomAt,
        ZOOM_STEP,
        clampPan,
        type Point,
        type Size,
        type View,
    } from "./screenshot-view.js";

    interface ThemeImage {
        src: string;
        /** Classes that show this image only in its own colour theme. */
        themeClass: string;
    }

    interface Props {
        open: boolean;
        alt: string;
        images: ThemeImage[];
        /** The screenshot's true size, in CSS pixels. */
        size: Size;
        callouts: ScreenshotCallout[];
        showCallouts: boolean;
    }

    let {
        open = $bindable(),
        alt,
        images,
        size,
        callouts,
        showCallouts = $bindable(),
    }: Props = $props();

    /** How far one arrow key press moves the screenshot, in CSS pixels. */
    const PAN_STEP = 80;

    let stage = $state<Size>({ width: 0, height: 0 });
    let stageElement = $state<HTMLElement | null>(null);
    let view = $state<View>({ zoom: 1, x: 0, y: 0 });
    let legend = $state(false);

    const fit = $derived(fitZoom(size, stage));

    // Mounts with the dialog, so each opening fits the screenshot to the stage as it is now; a
    // resize while open only keeps it on the stage.
    function measureStage(element: HTMLElement) {
        let placed = false;
        const observer = new ResizeObserver(() => {
            stage = { width: element.clientWidth, height: element.clientHeight };
            if (stage.width === 0 || stage.height === 0) return;
            if (placed) {
                view = clampPan(view, size, stage);
            } else {
                placed = true;
                view = { zoom: fitZoom(size, stage), x: 0, y: 0 };
            }
        });
        observer.observe(element);
        return () => observer.disconnect();
    }

    function zoomTo(zoom: number, focus: Point = { x: 0, y: 0 }) {
        view = zoomAt(view, zoom, focus, size, stage);
    }

    /** A point on the screen, measured from the centre of the stage. */
    function fromStageCentre(clientX: number, clientY: number): Point {
        const box = stageElement!.getBoundingClientRect();
        return { x: clientX - box.left - box.width / 2, y: clientY - box.top - box.height / 2 };
    }

    const pointers = new SvelteMap<number, Point>();
    let pinch: { distance: number; zoom: number } | null = null;

    const spread = () => {
        const [a, b] = [...pointers.values()];
        return {
            distance: Math.hypot(a.x - b.x, a.y - b.y),
            centre: { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 },
        };
    };

    function onpointerdown(event: PointerEvent) {
        stageElement!.setPointerCapture(event.pointerId);
        pointers.set(event.pointerId, { x: event.clientX, y: event.clientY });
        if (pointers.size === 2) pinch = { distance: spread().distance, zoom: view.zoom };
    }

    function onpointermove(event: PointerEvent) {
        const previous = pointers.get(event.pointerId);
        if (!previous) return;
        pointers.set(event.pointerId, { x: event.clientX, y: event.clientY });

        if (pointers.size === 1) {
            view = panBy(view, { x: event.clientX - previous.x, y: event.clientY - previous.y }, size, stage);
        } else if (pinch && pointers.size === 2) {
            const { distance, centre } = spread();
            zoomTo((pinch.zoom * distance) / pinch.distance, fromStageCentre(centre.x, centre.y));
        }
    }

    function onpointerup(event: PointerEvent) {
        pointers.delete(event.pointerId);
        if (pointers.size < 2) pinch = null;
    }

    function ondblclick(event: MouseEvent) {
        const focus = fromStageCentre(event.clientX, event.clientY);
        if (view.zoom > fit + 0.01) zoomTo(fit);
        else zoomTo(Math.max(1, fit * 2), focus);
    }

    // Attached by hand rather than with `onwheel`, which Svelte adds as a passive listener: the
    // page would scroll behind the dialog as well as the screenshot zooming.
    function wheelZoom(element: HTMLElement) {
        const onwheel = (event: WheelEvent) => {
            event.preventDefault();
            const factor = Math.exp(-event.deltaY * 0.0015);
            zoomTo(view.zoom * factor, fromStageCentre(event.clientX, event.clientY));
        };
        element.addEventListener("wheel", onwheel, { passive: false });
        return () => element.removeEventListener("wheel", onwheel);
    }

    function onkeydown(event: KeyboardEvent) {
        if (event.altKey || event.ctrlKey || event.metaKey) return;
        const arrow = ARROW_PAN[event.key];
        if (arrow) {
            view = panBy(view, { x: arrow.x * PAN_STEP, y: arrow.y * PAN_STEP }, size, stage);
            event.preventDefault();
            return;
        }
        switch (event.key) {
            case "+":
            case "=":
                zoomTo(view.zoom * ZOOM_STEP);
                break;
            case "-":
                zoomTo(view.zoom / ZOOM_STEP);
                break;
            case "0":
                zoomTo(fit);
                break;
            case "1":
                zoomTo(1);
                break;
            default:
                return;
        }
        event.preventDefault();
    }
</script>

<Dialog.Root bind:open>
    <Dialog.Content
        fullscreen
        showClose={false}
        class="flex flex-col"
        data-testid="screenshot-inspector"
        {onkeydown}
    >
        <div class="flex flex-wrap items-center gap-1 border-b border-border/60 px-3 py-2">
            <Dialog.Title class="sr-only">Screenshot</Dialog.Title>
            <p class="mr-auto hidden text-sm text-muted-foreground md:block">
                Scroll or pinch to zoom. Drag to move.
            </p>

            <Button
                variant="ghost"
                size="icon-sm"
                aria-label="Zoom out"
                disabled={view.zoom <= MIN_ZOOM}
                onclick={() => zoomTo(view.zoom / ZOOM_STEP)}
            >
                <ZoomOut />
            </Button>
            <output class="w-12 text-center text-sm tabular-nums" aria-live="polite" aria-label="Zoom">
                {Math.round(view.zoom * 100)}%
            </output>
            <Button
                variant="ghost"
                size="icon-sm"
                aria-label="Zoom in"
                disabled={view.zoom >= MAX_ZOOM}
                onclick={() => zoomTo(view.zoom * ZOOM_STEP)}
            >
                <ZoomIn />
            </Button>
            <Button variant="ghost" size="icon-sm" aria-label="Fit to screen" onclick={() => zoomTo(fit)}>
                <Shrink />
            </Button>
            <Button variant="ghost" size="sm" onclick={() => zoomTo(1)}>Actual size</Button>

            {#if callouts.length > 0}
                <Toggle size="sm" bind:pressed={showCallouts}>
                    <Tag aria-hidden="true" />
                    Labels
                </Toggle>
            {/if}

            <Dialog.Close>
                {#snippet child({ props })}
                    <Button {...props} variant="ghost" size="icon-sm" aria-label="Close" class="ml-1">
                        <X />
                    </Button>
                {/snippet}
            </Dialog.Close>
        </div>

        <div
            bind:this={stageElement}
            class="relative flex-1 cursor-grab touch-none select-none overflow-hidden active:cursor-grabbing"
            role="presentation"
            {onpointerdown}
            {onpointermove}
            {onpointerup}
            onpointercancel={onpointerup}
            {ondblclick}
            {@attach measureStage}
            {@attach wheelZoom}
        >
            <div
                class="absolute left-[calc(50%+var(--pan-x))] top-[calc(50%+var(--pan-y))] h-(--shown-height) w-(--shown-width) -translate-x-1/2 -translate-y-1/2"
                style:--shown-width="{size.width * view.zoom}px"
                style:--shown-height="{size.height * view.zoom}px"
                style:--pan-x="{view.x}px"
                style:--pan-y="{view.y}px"
            >
                {#each images as image (image.src)}
                    <img
                        src={image.src}
                        {alt}
                        draggable="false"
                        class="size-full max-w-none rounded-md shadow-lg {image.themeClass}"
                    />
                {/each}
                {#if showCallouts}
                    <ScreenshotCallouts {callouts} detailSources={images.map((image) => image.src)} bind:legend />
                {/if}
            </div>
            {#if showCallouts && legend}
                <ScreenshotLegend
                    {callouts}
                    class="absolute bottom-3 left-3 max-w-[calc(100%-1.5rem)] rounded-md bg-background/90 p-3 shadow-lg ring-1 ring-border/60"
                />
            {/if}
        </div>
    </Dialog.Content>
</Dialog.Root>
