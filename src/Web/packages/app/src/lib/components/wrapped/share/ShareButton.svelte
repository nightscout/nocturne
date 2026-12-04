<!--
  Share for one story entry: draws the entry's 1080 x 1920 card, shows it, and offers the device's
  share sheet when it takes image files, or a download. Renders nothing for an entry with no card.
-->
<script lang="ts">
  import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
  import Download from "@lucide/svelte/icons/download";
  import LoaderCircle from "@lucide/svelte/icons/loader-circle";
  import Share2 from "@lucide/svelte/icons/share-2";
  import { onDestroy } from "svelte";
  import { toast } from "svelte-sonner";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { KEY_CLOSE, STORY_KEYS } from "../engine/keys.js";
  import type { SlideEntry } from "../engine/story.js";
  import { cardText, cardTitle } from "./card-text.svelte.js";
  import { isShareCancel, renderShareCard } from "./share-card.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
    /** `tool` sits in the story's top bar; `pill` under the coda's card. */
    variant?: "tool" | "pill";
    /** Called as the share view opens and closes, so the story can hold still while it is open. */
    onopenchange?: (open: boolean) => void;
  }

  let { entry, story, variant = "tool", onopenchange }: Props = $props();

  let open = $state(false);
  let file = $state<File | null>(null);
  let url = $state<string | null>(null);
  /** The card's words, as the preview's text alternative. */
  let alt = $state("");
  let trigger = $state<HTMLElement | null>(null);
  /**
   * The story's dark root, where the view opens so it takes the story's theme and ink. Outside a
   * story the view opens in the page's body.
   */
  const theme = $derived(trigger?.closest<HTMLElement>(".dark") ?? undefined);

  const coda = $derived(entry.slide.kind === WrappedSlideKind.Coda);
  /** Every coda has a card; a slide has one when it has words for it. */
  const hasCard = $derived(coda || cardText(entry.slide, story) !== null);
  const year = $derived(story.year ?? 0);
  const canShare = $derived(!!file && typeof navigator.canShare === "function" && navigator.canShare({ files: [file] }));

  /** Counts the drawings started, so one that ends after its view closed is dropped. */
  let drawing = 0;

  function setOpen(next: boolean) {
    if (open === next) return;
    open = next;
    if (!next) {
      drawing++;
      if (url) URL.revokeObjectURL(url);
      url = null;
      file = null;
      alt = "";
    }
    onopenchange?.(next);
  }

  onDestroy(() => {
    drawing++;
    if (url) URL.revokeObjectURL(url);
  });

  async function start() {
    if (!trigger) return;
    const mine = ++drawing;
    setOpen(true);
    try {
      const made = await renderShareCard(entry, story, trigger);
      if (mine !== drawing) return;
      file = made.file;
      alt = made.text;
      url = URL.createObjectURL(made.file);
    } catch (err) {
      if (mine !== drawing) return;
      console.error("Failed to draw the share card:", err);
      toast.error("Could not make the image. Try again.");
      setOpen(false);
    }
  }

  async function share() {
    if (!file) return;
    try {
      await navigator.share({ files: [file], title: cardTitle(year) });
      toast.success("Image shared.");
      setOpen(false);
    } catch (err) {
      if (isShareCancel(err)) return;
      console.error("Failed to share the card:", err);
      toast.error("Could not share the image. Save it, then share it from your files.");
    }
  }

  /** The story's keys would move it on behind the open view; Escape closes the view, not the story. */
  function holdKeys(event: KeyboardEvent) {
    if (!open) return;
    if (event.key === KEY_CLOSE) {
      event.preventDefault();
      event.stopPropagation();
      setOpen(false);
    } else if (STORY_KEYS.has(event.key)) {
      event.stopPropagation();
    }
  }
</script>

<svelte:window onkeydowncapture={holdKeys} />

{#if hasCard && variant === "pill"}
  <Button size="touch" bind:ref={trigger} onclick={start}>
    <Share2 size={18} aria-hidden="true" />
    Share your card
  </Button>
{:else if hasCard}
  <Button variant="overlay" size="icon-touch" bind:ref={trigger} onclick={start} aria-label="Share this slide">
    <Share2 size={18} aria-hidden="true" />
  </Button>
{/if}

<Dialog.Root {open} onOpenChange={setOpen}>
  <Dialog.Content class="sm:max-w-sm" portalProps={{ to: theme }}>
    <Dialog.Header>
      <Dialog.Title>{coda ? "Share your card" : "Share this slide"}</Dialog.Title>
      <Dialog.Description>
        {#if coda}The image shows only what this card shows.{:else}The image shows only what this slide shows.{/if}
      </Dialog.Description>
    </Dialog.Header>

    <div class="mx-auto grid aspect-[9/16] h-[min(60dvh,28rem)] place-items-center overflow-hidden rounded-md bg-muted">
      {#if url}
        <img src={url} {alt} class="size-full object-contain" />
      {:else}
        <LoaderCircle class="size-6 animate-spin text-muted-foreground" aria-hidden="true" />
      {/if}
    </div>
    <span class="sr-only" role="status">{url ? "The image is ready" : "Making the image"}</span>

    <Dialog.Footer>
      {#if file && url}
        {#if canShare}
          <Button onclick={share}>
            <Share2 aria-hidden="true" />
            Share
          </Button>
        {/if}
        <Button variant={canShare ? "outline" : "default"} href={url} download={file.name}>
          <Download aria-hidden="true" />
          Save image
        </Button>
      {/if}
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
