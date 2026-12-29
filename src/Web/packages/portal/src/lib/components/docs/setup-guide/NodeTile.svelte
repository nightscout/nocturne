<script lang="ts">
  import { cn } from "@nocturne/ui/utils";
  import type { PictureNode } from "./types.js";

  interface Props {
    node: Pick<PictureNode, "logo" | "icon" | "empty">;
    size?: "sm" | "default" | "lg";
    class?: string;
  }

  let { node, size = "default", class: className }: Props = $props();
</script>

<span
  aria-hidden="true"
  class={cn(
    "relative flex shrink-0 items-center justify-center overflow-hidden rounded-lg text-muted-foreground",
    node.empty ? "border border-dashed border-muted-foreground/50 bg-background" : "bg-muted",
    size === "sm" && "size-8",
    size === "default" && "size-10",
    size === "lg" && "size-12",
    className
  )}
>
  {#if node.logo === "nocturne.png"}
    <!-- The logo has no transparency, so each theme gets the file with its own background. -->
    <img src="/logos/nocturne-light.png" alt="" class="size-full object-cover dark:hidden" />
    <img src="/logos/nocturne.png" alt="" class="hidden size-full object-cover dark:block" />
  {:else if node.logo}
    <img src="/logos/{node.logo}" alt="" class="size-full object-cover" />
  {:else if node.icon}
    <node.icon class="size-5" />
  {/if}
</span>
