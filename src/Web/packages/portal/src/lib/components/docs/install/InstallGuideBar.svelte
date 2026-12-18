<script lang="ts">
    import Globe from "@lucide/svelte/icons/globe";
    import Check from "@lucide/svelte/icons/check";
    import { Button } from "@nocturne/ui/ui/button";
    import { getInstallGuide } from "./guide.svelte.js";

    interface Step {
        /** The id of the step's heading. */
        id: string;
        title: string;
    }

    interface Props {
        steps: Step[];
    }

    let { steps }: Props = $props();

    const guide = getInstallGuide();

    let bar = $state<HTMLElement | null>(null);
    // -1 is above the first step.
    let current = $state(-1);

    // The step whose heading last passed under the bar. A route choice adds and removes
    // headings, so each pass looks them up again.
    function locate() {
        const line = (bar?.getBoundingClientRect().bottom ?? 0) + 64;
        let found = -1;
        steps.forEach((step, index) => {
            const heading = document.getElementById(step.id);
            if (heading && heading.getBoundingClientRect().top <= line) found = index;
        });
        current = found;
    }

    $effect(() => {
        let frame = 0;
        const onScroll = () => {
            cancelAnimationFrame(frame);
            frame = requestAnimationFrame(locate);
        };
        locate();
        window.addEventListener("scroll", onScroll, { passive: true });
        window.addEventListener("resize", onScroll);
        return () => {
            cancelAnimationFrame(frame);
            window.removeEventListener("scroll", onScroll);
            window.removeEventListener("resize", onScroll);
        };
    });
</script>

{#if guide}
    <div
        bind:this={bar}
        data-install-bar
        class="not-prose clear-both sticky top-[calc(4rem+1px)] z-30 -mx-4 mb-8 border-y border-border/60 bg-background/90 px-4 py-2.5 backdrop-blur-md sm:mx-0 sm:rounded-lg sm:border"
    >
        <div class="flex flex-wrap items-center gap-x-6 gap-y-2">
            <div class="flex min-w-0 flex-1 basis-64 items-center gap-2 text-sm">
                <Globe class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
                {#if guide.host}
                    <span class="truncate font-medium text-foreground">{guide.host}</span>
                    <Button variant="link" size="inline" onclick={() => guide.focusDomain()}>
                        Change
                    </Button>
                {:else}
                    <Button variant="outline" size="xs" onclick={() => guide.focusDomain()}>
                        Enter your domain
                    </Button>
                {/if}
            </div>

            <nav aria-label="Steps in this guide" class="flex min-w-0 items-center gap-3">
                <ol class="m-0 flex list-none items-center gap-1.5 p-0">
                    {#each steps as step, index (step.id)}
                        <li>
                            <a
                                href="#{step.id}"
                                title={step.title}
                                aria-label="Step {index + 1}: {step.title}"
                                aria-current={index === current ? "step" : undefined}
                                class="flex size-6 items-center justify-center rounded-full border text-xs font-medium no-underline transition-colors
                                    {index === current
                                    ? 'border-primary bg-primary text-primary-foreground'
                                    : index < current
                                      ? 'border-primary/40 bg-primary/10 text-foreground hover:bg-primary/20'
                                      : 'border-border text-muted-foreground hover:bg-accent hover:text-foreground'}"
                            >
                                {#if index < current}
                                    <Check class="size-3" aria-hidden="true" />
                                {:else}
                                    {index + 1}
                                {/if}
                            </a>
                        </li>
                    {/each}
                </ol>
                <p class="m-0 truncate text-sm text-muted-foreground">
                    {#if current >= 0}
                        <span class="text-foreground">{steps[current].title}</span>
                    {:else}
                        {steps.length} steps
                    {/if}
                </p>
            </nav>
        </div>
    </div>
{/if}
