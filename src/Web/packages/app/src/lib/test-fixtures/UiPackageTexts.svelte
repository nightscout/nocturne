<!-- Every component of @nocturne/ui that has a text of its own, given none by its caller. -->
<script lang="ts">
  import * as Breadcrumb from "#lib/components/ui/breadcrumb/index.js";
  import { Calendar } from "#lib/components/ui/calendar/index.js";
  import * as Command from "#lib/components/ui/command/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import * as NavigationMenu from "#lib/components/ui/navigation-menu/index.js";
  import * as Pagination from "#lib/components/ui/pagination/index.js";
  import { RangeCalendar } from "#lib/components/ui/range-calendar/index.js";
  import * as Sheet from "#lib/components/ui/sheet/index.js";
  import { Toaster } from "#lib/components/ui/sonner/index.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import GlucoseValueIndicator from "@nocturne/ui/ui/glucose-value-indicator.svelte";
</script>

<div data-part="pagination">
  <Pagination.Root count={30} perPage={10}>
    {#snippet children({ pages })}
      <Pagination.PrevButton />
      {#each pages as page (page.key)}
        {#if page.type === "page"}
          <Pagination.Link {page} isActive={false} />
        {/if}
      {/each}
      <Pagination.Ellipsis />
      <Pagination.NextButton />
    {/snippet}
  </Pagination.Root>
</div>

<div data-part="breadcrumb">
  <Breadcrumb.Root><Breadcrumb.Ellipsis /></Breadcrumb.Root>
</div>

<!-- A portal renders nothing on the server, so the content is drawn in place. -->
<div data-part="dialog">
  <Dialog.Root open>
    <Dialog.Content portalProps={{ disabled: true }} preventScroll={false}>-</Dialog.Content>
  </Dialog.Root>
</div>

<div data-part="sheet">
  <Sheet.Root open>
    <Sheet.Content portalProps={{ disabled: true }} preventScroll={false}>-</Sheet.Content>
  </Sheet.Root>
</div>

<div data-part="calendar"><Calendar type="single" /></div>

<div data-part="range-calendar"><RangeCalendar captionLayout="dropdown" /></div>

<div data-part="command">
  <Command.Dialog><Command.Empty /></Command.Dialog>
  <Command.Root><Command.List /></Command.Root>
</div>

<div data-part="navigation-menu"><NavigationMenu.Root viewport={false} /></div>

<div data-part="toaster"><Toaster /></div>

<div data-part="glucose">
  <Tooltip.Provider>
    <GlucoseValueIndicator displayValue="100" statusText="-" onSyncClick={() => {}} />
  </Tooltip.Provider>
</div>
