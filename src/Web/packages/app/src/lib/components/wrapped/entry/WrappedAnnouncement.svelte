<!--
  Says once that the year in review is open. Kept with the coach marks, per person per tenant, for
  one year: opening the review, here or anywhere else, and closing the dialog all count as seen. It waits until no coach
  mark tip is on screen, so it never opens over a tour.
-->
<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { getCoachMarkContext } from "@nocturne/coach";
  import { getAll, updateStatus } from "#lib/api/generated/coachMarks.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { CHAPTERS } from "../engine/chapters.js";
  import { makeStars } from "../engine/field.js";
  import { announcementKey } from "./announcement.js";
  import { openWrapped } from "./availability.svelte.js";

  interface Props {
    /** Whether the viewer may read reports, which a year in review is one of. */
    allowed: boolean;
  }

  let { allowed }: Props = $props();

  /** Longer than the coach marks take to settle on their next tip, so it opens only between tours. */
  const QUIET_MS = 1500;

  const wrapped = openWrapped(() => allowed);
  const marksQuery = $derived(wrapped.year ? getAll() : null);
  const markKey = $derived(wrapped.year ? announcementKey(wrapped.year) : null);

  /** Set as the person answers, ahead of the refreshed coach marks that agree. */
  let answeredHere = $state<string | null>(null);
  const seen = $derived(
    !markKey ||
      answeredHere === markKey ||
      !marksQuery ||
      marksQuery.current === undefined ||
      marksQuery.current.some(
        (mark) =>
          mark.markKey === markKey && (mark.status === "dismissed" || mark.status === "completed")
      )
  );

  const coach = getCoachMarkContext();
  /** Set once it opens, so a coach mark that starts behind it does not close it. */
  let opened = $state(false);
  $effect(() => {
    if (seen || opened || coach?.tipShown) return;
    if (!coach) {
      opened = true;
      return;
    }
    const timer = setTimeout(() => (opened = true), QUIET_MS);
    return () => clearTimeout(timer);
  });

  const sky = `linear-gradient(to bottom, ${CHAPTERS.Cover.sky.top}, ${CHAPTERS.Rhythm.sky.low} 55%, ${CHAPTERS.Coda.sky.mid} 82%, ${CHAPTERS.Coda.sky.low})`;
  const stars = makeStars(24, 2026);

  async function answer(status: "dismissed" | "completed") {
    const key = markKey;
    if (!key || answeredHere === key) return;
    answeredHere = key;
    try {
      await updateStatus({ key, request: { status } });
    } catch (err) {
      console.error("Failed to keep the year in review announcement as seen:", err);
    }
  }

  async function openReview() {
    void answer("completed");
    await goto(resolve("/(authenticated)/wrapped"));
  }
</script>

{#if wrapped.year}
  <Dialog.Root open={opened && !seen} onOpenChange={(open) => !open && answer("dismissed")}>
    <Dialog.Content
      class="overflow-hidden sm:max-w-sm"
      showClose={false}
      data-testid="wrapped-announcement"
    >
      <div class="relative -mx-6 -mt-6 h-28 bg-(image:--sky)" style:--sky={sky} aria-hidden="true">
        <svg viewBox="0 0 320 112" preserveAspectRatio="none" class="absolute inset-0 size-full">
          {#each stars as star, i (i)}
            <circle
              cx={star.u * 320}
              cy={star.v * 112}
              r={star.r}
              class="fill-white"
              opacity={star.a}
            />
          {/each}
        </svg>
      </div>
      <Dialog.Header>
        <Dialog.Title>Your year in review is ready</Dialog.Title>
        <Dialog.Description>See what went well in {wrapped.year}.</Dialog.Description>
      </Dialog.Header>
      <Dialog.Footer>
        <Button variant="outline" onclick={() => answer("dismissed")}>Not now</Button>
        <Button onclick={openReview}>Open</Button>
      </Dialog.Footer>
    </Dialog.Content>
  </Dialog.Root>
{/if}
