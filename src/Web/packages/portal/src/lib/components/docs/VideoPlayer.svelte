<script lang="ts">
  import { syncedAsset } from "#lib/synced-asset.js";
  import { VIDEOS, videoFile } from "#lib/data/videos.js";
  import { track } from "#lib/analytics.js";

  interface Props {
    id: string;
    preload?: "none" | "metadata";
    player?: HTMLVideoElement;
  }

  let { id, preload = "none", player = $bindable() }: Props = $props();

  // A stale id throws rather than degrading, so a docs page naming a video that was never
  // published fails the prerendered build instead of shipping a broken player.
  const entry = $derived.by(() => {
    const found = VIDEOS[id];
    if (!found) {
      throw new Error(
        `Video "${id}" is not in the @nocturne/video manifest. Render and publish it (pnpm --filter @nocturne/video run publish), or correct the id.`
      );
    }
    return found;
  });

  // Once each per pageview: a replay or a scrub back to the start is not a second viewer.
  let played = false;
  let completed = false;

  function onplay() {
    if (played) return;
    played = true;
    track("Video Play", { video: id });
  }

  function onended() {
    if (completed) return;
    completed = true;
    track("Video Complete", { video: id });
  }
</script>

<!-- The films carry no sound; their notes are on screen and in the transcript. -->
<video
  bind:this={player}
  controls
  playsinline
  {preload}
  poster={syncedAsset(videoFile(entry.poster).slice(1))}
  width={entry.width}
  height={entry.height}
  aria-label={entry.watch.title}
  class="w-full h-auto rounded-lg border border-border/60 bg-muted/30"
  {onplay}
  {onended}
>
  <source src={syncedAsset(videoFile(entry.video).slice(1))} type="video/mp4" />
</video>
