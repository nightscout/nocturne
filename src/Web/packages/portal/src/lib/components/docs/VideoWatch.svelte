<script lang="ts">
  import { onMount } from "svelte";
  import { replaceState } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { VIDEOS, clockTime, momentIn, momentQuery } from "#lib/data/videos.js";
  import VideoPlayer from "./VideoPlayer.svelte";
  import VideoTranscript from "./VideoTranscript.svelte";

  interface Props {
    id: string;
    shownOn: { title: string; slug: string }[];
  }

  let { id, shownOn }: Props = $props();

  const entry = $derived(VIDEOS[id]);
  const published = $derived(
    new Date(entry.uploadDate).toLocaleDateString("en-US", {
      year: "numeric",
      month: "long",
      day: "numeric",
      timeZone: "UTC",
    })
  );

  let player = $state<HTMLVideoElement>();

  /** A browser can ignore a move that is made before it knows how long the video is. */
  function moveTo(seconds: number) {
    const video = player;
    if (!video) return;
    const move = () => (video.currentTime = seconds);
    if (video.readyState > 0) move();
    else video.addEventListener("loadedmetadata", move, { once: true });
  }

  onMount(() => {
    const moment = momentIn(location.search, entry.duration);
    if (moment !== undefined) moveTo(moment);
  });

  function playChapter(event: MouseEvent, start: number) {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey)
      return;
    event.preventDefault();
    replaceState(resolve(`/docs/videos/[id]${momentQuery(start)}`, { id }), {});
    moveTo(start);
    player?.scrollIntoView({ block: "nearest" });
    // A browser that refuses to play leaves the video at the chapter, with its own play button.
    void player?.play().catch(() => {});
  }
</script>

<div class="max-w-4xl">
  <h1>{entry.watch.title}</h1>

  <div class="not-prose">
    <VideoPlayer {id} preload="metadata" bind:player />
  </div>

  <p>{entry.watch.description}</p>
  <p class="text-sm text-muted-foreground">
    Length {clockTime(entry.duration)}, without sound. Published
    <time datetime={entry.uploadDate}>{published}</time>.
  </p>

  <h2>Chapters</h2>
  <ol class="not-prose space-y-2">
    {#each entry.chapters as chapter (chapter.start)}
      <li>
        <a
          class="flex gap-3 underline-offset-4 hover:underline"
          href={resolve(`/docs/videos/[id]${momentQuery(chapter.start)}`, { id })}
          onclick={(event) => playChapter(event, chapter.start)}
        >
          <span class="w-10 shrink-0 text-right tabular-nums text-muted-foreground">
            {clockTime(chapter.start)}
          </span>
          <span>{chapter.name}</span>
        </a>
      </li>
    {/each}
  </ol>

  {#if shownOn.length > 0}
    <h2>Read more</h2>
    <ul>
      {#each shownOn as { title, slug } (slug)}
        <li><a href={resolve("/docs/[...slug]", { slug })}>{title}</a></li>
      {/each}
    </ul>
  {/if}

  <div class="not-prose">
    <VideoTranscript {id} />
  </div>
</div>
