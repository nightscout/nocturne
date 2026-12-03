<!--
  The dashboard's way in to the year in review: shown while the review is open, until the person
  dismisses it for that year. The dismissal is kept with the coach marks, per person per tenant.
-->
<script lang="ts">
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import X from "@lucide/svelte/icons/x";
  import { getAll, updateStatus } from "#lib/api/generated/coachMarks.generated.remote.js";
  import { getAvailability } from "#lib/api/generated/wrappeds.generated.remote.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { CHAPTERS } from "../engine/chapters.svelte.js";
  import { makeStars } from "../engine/field.js";

  const allowed = satisfiesScope(page.data.effectivePermissions ?? [], "reports.read");
  const availabilityQuery = allowed ? getAvailability() : null;
  const marksQuery = allowed ? getAll() : null;

  const availability = $derived(availabilityQuery?.current);
  const year = $derived(availability?.available && availability.year ? availability.year : null);
  const markKey = $derived(year ? `wrapped.entry.${year}` : null);

  /** Hidden at once on dismissal, ahead of the refreshed coach marks that agree. */
  let dismissedHere = $state<string | null>(null);
  const marksKnown = $derived(marksQuery?.current !== undefined || marksQuery?.error !== undefined);
  const dismissed = $derived(
    !!markKey &&
      (dismissedHere === markKey ||
        !!marksQuery?.current?.some((mark) => mark.markKey === markKey && mark.status === "dismissed")),
  );
  const shown = $derived(!!year && marksKnown && !dismissed);

  /** The story's night, dusk at the top to sunrise at the bottom, with a few of its stars. */
  const sky = `linear-gradient(to bottom, ${CHAPTERS.Cover.sky.top}, ${CHAPTERS.Rhythm.sky.low} 55%, ${CHAPTERS.Coda.sky.mid} 82%, ${CHAPTERS.Coda.sky.low})`;
  const stars = makeStars(14, 2026);

  async function dismiss() {
    if (!markKey) return;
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

{#if shown && year}
  <section class="flex items-center gap-3 rounded-lg border bg-card p-3 @md:p-4" data-testid="wrapped-entry">
    <a href={resolve("/wrapped")} class="group flex min-w-0 flex-1 items-center gap-4">
      <span class="relative h-16 w-9 shrink-0 overflow-hidden rounded-md" style:background={sky} aria-hidden="true">
        <svg viewBox="0 0 36 64" class="absolute inset-0 size-full">
          {#each stars as star, i (i)}
            <circle cx={star.u * 36} cy={star.v * 64} r={star.r * 0.8} fill="white" opacity={star.a} />
          {/each}
        </svg>
      </span>
      <span class="min-w-0">
        <span class="block font-medium">Your {year} in review is ready</span>
        <span class="block text-sm text-muted-foreground">See what went well this year.</span>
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
