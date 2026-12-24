<script lang="ts">
  import { Avatar as AvatarPrimitive } from "bits-ui";
  import { cn } from "../../../utils";

  let {
    ref = $bindable(null),
    class: className,
    ...restProps
  }: AvatarPrimitive.ImageProps = $props();
</script>

<AvatarPrimitive.Image
  bind:ref
  data-slot="avatar-image"
  class={cn("aspect-square size-full", className)}
  {...restProps}
>
  {#snippet child({ props })}
    <!-- A plain <img> with a spread gets an inline handler from the server; the web app's
         content-security-policy.ts says why it must not. -->
    <svelte:element this={"img"} {...props} />
  {/snippet}
</AvatarPrimitive.Image>
