<!-- The referral block of a public year in review: what Nocturne does, and a link to get it. -->
<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import { cn } from "#lib/utils/index.js";

  let { href, class: className }: { href: string; class?: string } = $props();
</script>

<div class={cn("flex flex-col items-center gap-4 text-center", className)}>
  <h2 class="m-0 font-brand text-wrapped-lead font-wrapped-lead text-balance">
    Make your own year in review
  </h2>
  <p class="m-0 max-w-[24em] text-wrapped-body text-pretty text-muted-foreground">
    Nocturne keeps your glucose data and makes a review of each year.
  </p>
  <Button size="touch" {href} rel="noopener noreferrer">Get Nocturne</Button>
</div>
