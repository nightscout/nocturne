<!--
  Says once that the year in review is open. Kept with the coach marks, per person per tenant, for
  one year: opening the review, here or anywhere else, and closing the dialog all count as seen. It
  opens when the shell's takeover queue gives it the floor, so never over a tour, and waits in the
  notification tray when the session's automatic opening went to something else.
-->
<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { getAll, updateStatus } from "#lib/api/generated/coachMarks.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { getTakeoverQueue } from "#lib/takeovers/takeover-queue.svelte.js";
  import { CHAPTERS } from "../engine/chapters.js";
  import { makeStars } from "../engine/field.js";
  import { announcementKey } from "./announcement.js";
  import { openWrapped } from "./availability.svelte.js";

  interface Props {
    /** Whether the viewer may read reports, which a year in review is one of. */
    allowed: boolean;
    /** Whether an import is still filling the history, which the review would count only part of. */
    importing?: boolean;
  }

  let { allowed, importing = false }: Props = $props();

  const wrapped = openWrapped(() => allowed);
  const marksQuery = $derived(wrapped.year ? getAll() : null);
  const markKey = $derived(wrapped.year ? announcementKey(wrapped.year) : null);

  /** Set as the person answers, ahead of the refreshed coach marks that agree. */
  let answeredHere = $state<string | null>(null);

  /**
   * Undefined until the availability and the coach marks are known. Marks that cannot be read count
   * as seen, so it never shows twice.
   */
  function wants(): boolean | undefined {
    if (importing) return false;
    if (!wrapped.known) return undefined;
    if (!markKey || !marksQuery) return false;
    if (answeredHere === markKey || marksQuery.error !== undefined) return false;
    const marks = marksQuery.current;
    if (marks === undefined) return undefined;
    return !marks.some(
      (mark) =>
        mark.markKey === markKey && (mark.status === "dismissed" || mark.status === "completed")
    );
  }

  const slot = getTakeoverQueue()?.request({
    id: "wrapped",
    wants,
    offer: () =>
      wrapped.year
        ? {
            title: "Your year in review is ready",
            description: `See what went well in ${wrapped.year}.`,
            open: openReview,
            dismiss: () => void answer("dismissed"),
          }
        : undefined,
  });
  const shown = $derived((slot ? slot.granted : true) && wants() === true);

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
  <Dialog.Root open={shown} onOpenChange={(open) => !open && answer("dismissed")}>
    <Dialog.Content
      class="overflow-hidden sm:max-w-sm print:hidden"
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
