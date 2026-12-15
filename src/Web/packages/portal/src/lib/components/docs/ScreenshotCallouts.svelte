<script lang="ts" module>
    export interface ScreenshotCallout {
        number: number;
        label: string;
        /** Centre of the anchor, as a percentage of the screenshot's width. */
        left: number;
        /** Centre of the anchor, as a percentage of the screenshot's height. */
        top: number;
    }
</script>

<script lang="ts">
    interface Props {
        callouts: ScreenshotCallout[];
    }

    let { callouts }: Props = $props();
</script>

{#each callouts as callout (callout.number)}
    <span
        class="pointer-events-none absolute left-(--chip-left) top-(--chip-top) -translate-x-1/2 -translate-y-1/2 flex items-center gap-1.5 whitespace-nowrap
               rounded-full border border-border/60 bg-background/90 px-2 py-1
               text-xs font-medium shadow-sm backdrop-blur-sm"
        style:--chip-left="{callout.left}%"
        style:--chip-top="{callout.top}%"
    >
        <span
            class="size-4 shrink-0 rounded-full bg-primary text-primary-foreground
                   text-2xs font-semibold flex items-center justify-center"
        >
            {callout.number}
        </span>
        {callout.label}
    </span>
{/each}
