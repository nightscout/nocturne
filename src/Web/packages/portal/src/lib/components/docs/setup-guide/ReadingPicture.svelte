<script lang="ts">
  import Clock from "@lucide/svelte/icons/clock";
  import { guide } from "./guide.svelte.js";

  const asker = $derived(guide.reading.asker);
</script>

<!-- No digits: a number here can be taken for the person's own reading. -->
<figure class="my-4 max-w-sm">
  <!-- With very large text there is no room for the lines. -->
  <div
    class="grid grid-cols-[auto_minmax(1rem,1fr)_auto] items-center gap-x-3 gap-y-4 rounded-xl border border-border bg-card p-5 @max-[18rem]:grid-cols-[auto_minmax(0,1fr)]"
  >
    <span class="flex h-10 items-center gap-2" aria-hidden="true">
      <span class="h-2 w-6 rounded-full bg-foreground"></span>
      <span class="h-2 w-6 rounded-full bg-foreground"></span>
      <span class="h-2 w-6 rounded-full bg-foreground"></span>
    </span>
    <span class="border-t border-muted-foreground/50 @max-[18rem]:hidden" aria-hidden="true"></span>
    <span class="text-sm font-medium">the number</span>
    <span class="flex items-center gap-2 text-muted-foreground" aria-hidden="true">
      <Clock class="size-4" />
      <span class="h-1.5 w-12 rounded-full bg-muted-foreground/60"></span>
    </span>
    <span class="border-t border-muted-foreground/50 @max-[18rem]:hidden" aria-hidden="true"></span>
    <span class="text-sm font-medium">the time</span>
  </div>
  <figcaption class="mt-2 text-xs text-muted-foreground">
    {asker.self ? "Example, not your reading" : "Example, not a real reading"}
  </figcaption>
</figure>
