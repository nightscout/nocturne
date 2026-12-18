<!--
  The year in review's card on the dashboard, until the person dismisses it. A dismissal is kept
  with the coach marks, per person per tenant, for one version of one year: a story whose period
  is still running and the final one are each announced.
-->
<script lang="ts">
  import { resolve } from "$app/paths";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import X from "@lucide/svelte/icons/x";
  import { getAll, updateStatus } from "#lib/api/generated/coachMarks.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { CHAPTERS } from "../engine/chapters.js";
  import { makeStars } from "../engine/field.js";

  interface Props {
    year: number;
    /** Whether the story's period is over, so its numbers no longer change. */
    final: boolean;
  }

  let { year, final }: Props = $props();

  const marksQuery = getAll();
  const markKey = $derived(final ? `wrapped.entry.${year}.final` : `wrapped.entry.${year}`);

  /** Hidden at once on dismissal, ahead of the refreshed coach marks that agree. */
  let dismissedHere = $state<string | null>(null);
  const marksKnown = $derived(marksQuery.current !== undefined || marksQuery.error !== undefined);
  const dismissed = $derived(
    dismissedHere === markKey ||
      !!marksQuery.current?.some((mark) => mark.markKey === markKey && mark.status === "dismissed")
  );
  const shown = $derived(marksKnown && !dismissed);

  /** The story's night, dusk at the top to sunrise at the bottom, with a few of its stars. */
  const sky = `linear-gradient(to bottom, ${CHAPTERS.Cover.sky.top}, ${CHAPTERS.Rhythm.sky.low} 55%, ${CHAPTERS.Coda.sky.mid} 82%, ${CHAPTERS.Coda.sky.low})`;
  const stars = makeStars(14, 2026);

  async function dismiss() {
    const key = markKey;
    dismissedHere = key;
    try {
      await updateStatus({ key, request: { status: "dismissed" } });
    } catch (err) {
      dismissedHere = null;
      console.error("Failed to dismiss the year in review card:", err);
    }
  }
</script>

{#if shown}
  <section
    class="flex items-center gap-3 rounded-lg border bg-card p-3 @md:p-4"
    data-testid="wrapped-entry"
  >
    <a
      href={resolve("/(authenticated)/wrapped")}
      class="group flex min-w-0 flex-1 items-center gap-4"
    >
      <span
        class="relative h-16 w-9 shrink-0 overflow-hidden rounded-md bg-(image:--sky)"
        style:--sky={sky}
        aria-hidden="true"
      >
        <svg viewBox="0 0 36 64" class="absolute inset-0 size-full">
          {#each stars as star, i (i)}
            <circle
              cx={star.u * 36}
              cy={star.v * 64}
              r={star.r * 0.8}
              class="fill-white"
              opacity={star.a}
            />
          {/each}
        </svg>
      </span>
      <span class="min-w-0">
        <span class="block font-medium">Your {year} in review is ready</span>
        <span class="block text-sm text-muted-foreground">See what went well in {year}.</span>
      </span>
      <ArrowRight
        class="ml-auto size-4 shrink-0 text-muted-foreground transition-transform group-hover:translate-x-0.5"
        aria-hidden="true"
      />
    </a>
    <Button variant="ghost" size="icon-sm" aria-label="Dismiss year in review" onclick={dismiss}>
      <X />
    </Button>
  </section>
{/if}
