<script lang="ts">
  import { Debounced } from "runed";
  import { search } from "#lib/api/generated/notes.generated.remote.js";
  import { chartTimeHref } from "#lib/components/dashboard/glucose-chart/day-in-review.js";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { EmptyState, NotAvailable, ReadFailed } from "#lib/components/shared/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as InputGroup from "#lib/components/ui/input-group/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { formatMediumDateTime, formatNumber } from "#lib/utils/formatting.js";
  import ChevronLeft from "@lucide/svelte/icons/chevron-left";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import Search from "@lucide/svelte/icons/search";
  import StickyNote from "@lucide/svelte/icons/sticky-note";

  const PAGE_SIZE = 50;

  let text = $state("");
  const debounced = new Debounced(() => text.trim(), 300);
  const words = $derived(debounced.current);
  // Another search starts at its newest note.
  let offset = $derived.by(() => {
    void words;
    return 0;
  });

  const found = $derived(
    search({ query: words || undefined, limit: PAGE_SIZE, offset, includeTotal: true })
  );
  const notes = $derived(found.current?.data ?? []);
  const total = $derived(found.current?.pagination?.total ?? 0);
  const hasNewer = $derived(offset > 0);
  const hasOlder = $derived(offset + notes.length < total);
  const readable = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "treatments.read")
  );
  const dayHref = $derived(chartTimeHref());
</script>

<svelte:head>
  <title>Notes - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl space-y-6 p-6">
  <div class="flex items-center gap-3">
    <div class="flex size-12 shrink-0 items-center justify-center rounded-lg bg-primary/10">
      <StickyNote class="size-6 text-primary" />
    </div>
    <div>
      <h1 class="text-3xl font-bold tracking-tight">Notes</h1>
      <p class="text-muted-foreground">All notes, the newest first</p>
    </div>
  </div>

  {#if !readable}
    <NotAvailable />
  {:else}
    <InputGroup.Root>
      <InputGroup.Addon>
        <Search aria-hidden="true" />
      </InputGroup.Addon>
      <InputGroup.Input
        type="search"
        placeholder="Search the notes"
        aria-label="Search the notes"
        maxlength={200}
        bind:value={text}
      />
    </InputGroup.Root>

    {@render list()}
  {/if}
</div>

{#snippet list()}
  {#if found.error}
    <ReadFailed message="Could not load the notes. Reload the page to try again." />
  {:else if !found.current}
    <Skeleton class="h-40 w-full rounded-lg" data-testid="notes-loading" />
  {:else if total === 0 && words}
    <EmptyState art="magnifying-glass" title={`No notes contain "${words}"`} />
  {:else if total === 0}
    <EmptyState art="report-pages" title="No notes yet">
      Add a note to a dose, or by itself, when you log an event.
    </EmptyState>
  {:else}
    <ul class="divide-y rounded-lg border">
      {#each notes as note (note.id)}
        <li class="space-y-1 p-4">
          <div class="flex flex-wrap items-baseline gap-x-3 text-sm text-muted-foreground">
            {#if dayHref && note.mills != null}
              {@const href = dayHref(new Date(note.mills))}
              <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- dayInReviewHref resolves it -->
              <a {href} class="underline underline-offset-2 hover:text-foreground">
                {formatMediumDateTime(note.mills)}
              </a>
            {:else}
              <span>{formatMediumDateTime(note.mills)}</span>
            {/if}
            {#if note.author}
              <span class="wrap-anywhere">{note.author}</span>
            {/if}
          </div>
          <p class="whitespace-pre-wrap wrap-anywhere">{note.text}</p>
        </li>
      {/each}
    </ul>
    <div class="flex items-center justify-between gap-2">
      <p class="text-sm text-muted-foreground tabular-nums">
        {formatNumber(offset + 1)}–{formatNumber(offset + notes.length)} of {formatNumber(total)}
      </p>
      {#if hasNewer || hasOlder}
        <div class="flex gap-2">
          <Button
            variant="outline"
            size="sm"
            disabled={!hasNewer}
            onclick={() => (offset = Math.max(0, offset - PAGE_SIZE))}
          >
            <ChevronLeft class="mr-1 size-4" aria-hidden="true" />
            Newer
          </Button>
          <Button
            variant="outline"
            size="sm"
            disabled={!hasOlder}
            onclick={() => (offset += PAGE_SIZE)}
          >
            Older
            <ChevronRight class="ml-1 size-4" aria-hidden="true" />
          </Button>
        </div>
      {/if}
    </div>
  {/if}
{/snippet}
