<script lang="ts">
    import type { ScreenshotCallout } from "./ScreenshotCallouts.svelte";

    interface Props {
        callouts: ScreenshotCallout[];
        class?: string;
    }

    let { callouts, class: className = "" }: Props = $props();
</script>

<!-- The labels of the numbered markers, for when they do not fit on the screenshot. -->
<ol class={["space-y-1 text-sm", className]}>
    {#each callouts as callout (callout.number)}
        <li class="flex items-center gap-2">
            <span
                class="flex size-5 shrink-0 items-center justify-center rounded-full bg-primary text-2xs font-semibold text-primary-foreground"
                aria-hidden="true"
            >
                {callout.number}
            </span>
            {callout.label}
        </li>
    {/each}
</ol>
