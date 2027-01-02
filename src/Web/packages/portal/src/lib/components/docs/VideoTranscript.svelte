<script lang="ts">
  import { VIDEOS } from "#lib/data/videos.js";

  let { id }: { id: string } = $props();

  const entry = $derived(VIDEOS[id]);
</script>

<details class="mt-3 rounded-lg border border-border/60 p-4">
  <summary class="cursor-pointer font-semibold">Transcript</summary>
  <div class="mt-3 space-y-3 text-sm">
    <p>{entry.summary}</p>
    {#each entry.transcript as scene, i (i)}
      <div>
        <p class="font-semibold">{scene.heading}</p>
        <ul class="list-disc space-y-1 pl-5">
          {#each scene.notes as note, j (j)}
            <li>{note}</li>
          {/each}
        </ul>
      </div>
    {/each}
  </div>
</details>
