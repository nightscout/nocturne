<script lang="ts">
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import { Badge } from "@nocturne/ui/ui/badge";

  interface Props {
    /** A resolved address. */
    href: string;
    title: string;
    desc: string;
    isNew?: boolean;
  }

  let { href, title, desc, isNew = false }: Props = $props();
</script>

<!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- the caller resolves it -->
<a {href} class="group flex items-start gap-4 py-5 no-underline text-inherit">
  <div class="flex-1">
    <h2
      class="m-0 mb-1 flex flex-wrap items-center gap-2 text-lg font-semibold text-foreground underline-offset-4 group-hover:underline"
    >
      {title}
      {#if isNew}<Badge variant="secondary">New</Badge>{/if}
    </h2>
    <p class="text-sm text-muted-foreground m-0">{desc}</p>
  </div>
  <ArrowRight
    class="size-5 mt-1 text-muted-foreground group-hover:text-foreground transition-colors"
    aria-hidden="true"
  />
</a>
