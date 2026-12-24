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
    <!-- Not a plain <img>: with a spread, the server writes inline load and error handlers on it,
         which a content security policy refuses. -->
    <svelte:element this={"img"} {...props} />
  {/snippet}
</AvatarPrimitive.Image>
