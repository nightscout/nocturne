<script lang="ts">
  import { SiteArrow } from "#lib/api/index.js";
  import ArrowDown from "@lucide/svelte/icons/arrow-down";
  import ArrowDownLeft from "@lucide/svelte/icons/arrow-down-left";
  import ArrowDownRight from "@lucide/svelte/icons/arrow-down-right";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import ArrowUp from "@lucide/svelte/icons/arrow-up";
  import ArrowUpLeft from "@lucide/svelte/icons/arrow-up-left";
  import ArrowUpRight from "@lucide/svelte/icons/arrow-up-right";
  import CircleDot from "@lucide/svelte/icons/circle-dot";

  let { arrow }: { arrow: SiteArrow } = $props();

  const ICONS = {
    [SiteArrow.Up]: ArrowUp,
    [SiteArrow.UpRight]: ArrowUpRight,
    [SiteArrow.Right]: ArrowRight,
    [SiteArrow.DownRight]: ArrowDownRight,
    [SiteArrow.Down]: ArrowDown,
    [SiteArrow.DownLeft]: ArrowDownLeft,
    [SiteArrow.Left]: ArrowLeft,
    [SiteArrow.UpLeft]: ArrowUpLeft,
    [SiteArrow.Center]: CircleDot,
  };
  const Icon = $derived(ICONS[arrow]);
</script>

<Icon class="size-4 shrink-0" aria-hidden="true" />
