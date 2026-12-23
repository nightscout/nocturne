<script lang="ts">
  import { Pagination as PaginationPrimitive } from "bits-ui";
  import { cn, type WithoutChild } from "../../../utils";
  import {
    type Props,
    buttonVariants,
  } from "../button/index.js";

  let {
    ref = $bindable(null),
    class: className,
    size = "icon",
    isActive = false,
    page,
    children,
    ...restProps
  }: WithoutChild<PaginationPrimitive.PageProps> &
    Props & {
      isActive: boolean;
    } = $props();
</script>

<PaginationPrimitive.Page
  bind:ref
  {page}
  aria-current={isActive ? "page" : undefined}
  data-slot="pagination-link"
  data-active={isActive}
  class={cn(
    buttonVariants({
      variant: isActive ? "outline" : "ghost",
      size,
    }),
    className
  )}
  {...restProps}
>
  <!-- bits-ui sets its own English aria-label on this part over the one it is given, and on the
       Next and Previous buttons of the calendars. The label after the props wins. -->
  {#snippet child({ props })}
    <button {...props} aria-label={`Page ${page.value}`}>
      {#if children}
        {@render children()}
      {:else}
        {page.value}
      {/if}
    </button>
  {/snippet}
</PaginationPrimitive.Page>
