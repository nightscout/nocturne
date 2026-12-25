<!--
  The reports header's menu: the links the report adds (ReportSlots.menuLinks), then printing, and Filters
  where the report reads the shared range.
-->
<script lang="ts">
  import EllipsisVertical from "@lucide/svelte/icons/ellipsis-vertical";
  import Printer from "@lucide/svelte/icons/printer";
  import Filter from "@lucide/svelte/icons/funnel";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import { PaintedMoment } from "#lib/forms/index.js";
  import type { ReportMenuLink } from "#lib/hooks/report-slots.svelte.js";

  interface Props {
    /** Runs the print flow; resolves true once the print dialog has closed. */
    print: () => Promise<boolean>;
    printing?: boolean;
    /** Opens the Filters panel; no Filters item without it. */
    openFilters?: () => void;
    links?: readonly ReportMenuLink[];
  }

  let { print, printing = false, openFilters, links = [] }: Props = $props();

  /** Print dialogs closed so far. print() cannot tell a printed page from a cancelled one. */
  let printed = $state(0);

  async function onPrint() {
    if (await print()) printed++;
  }
</script>

<PaintedMoment
  count={printed}
  artwork="report-pages"
  artClass="size-7"
  class="text-xs text-muted-foreground print:hidden"
>
  Sent to print
</PaintedMoment>
<DropdownMenu.Root>
  <DropdownMenu.Trigger>
    {#snippet child({ props })}
      <Button {...props} variant="outline" size="icon-sm" aria-label="Report actions">
        <EllipsisVertical aria-hidden="true" />
      </Button>
    {/snippet}
  </DropdownMenu.Trigger>
  <DropdownMenu.Content align="end" class="min-w-48">
    {#if links.length > 0}
      {#each links as link (link.href)}
        <DropdownMenu.Item>
          {#snippet child({ props })}
            <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- the report resolves its own links -->
            <a {...props} href={link.href}>
              {#if link.icon}<link.icon aria-hidden="true" />{/if}
              {link.label}
            </a>
          {/snippet}
        </DropdownMenu.Item>
      {/each}
      <DropdownMenu.Separator />
    {/if}
    <DropdownMenu.Item disabled={printing} onSelect={onPrint}>
      <Printer aria-hidden="true" />
      Print or save PDF
    </DropdownMenu.Item>
    {#if openFilters}
      <DropdownMenu.Item onSelect={openFilters}>
        <Filter aria-hidden="true" />
        Filters
      </DropdownMenu.Item>
    {/if}
  </DropdownMenu.Content>
</DropdownMenu.Root>
