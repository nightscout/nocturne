<script lang="ts">
  import {
    createPeopleView,
    deletePeopleView,
    reorderPeopleViews,
    updatePeopleView,
  } from "#lib/api/generated/peopleViews.generated.remote.js";
  import type {
    PeopleFilter,
    PeopleView,
    PeopleViewSummary,
    StaffGroup,
    TenantReviewThresholds,
  } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { tick } from "svelte";
  import { plural } from "#lib/utils/plural.js";
  import ArrowDown from "@lucide/svelte/icons/arrow-down";
  import ArrowUp from "@lucide/svelte/icons/arrow-up";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import PeopleColumnsMenu from "./PeopleColumnsMenu.svelte";
  import PeopleFilters from "./PeopleFilters.svelte";
  import {
    VIEW_NAME_MAX_LENGTH,
    isNameTaken,
    nothingToKeepMessage,
    viewLimitMessage,
    viewProblemMessages,
  } from "./people-views.svelte.js";
  import {
    MAX_SEARCH_LENGTH,
    PLAIN,
    decodeSort,
    encodeSort,
    hasDefaultOrder,
    isWorthKeeping,
    shownOfView,
    viewRequest,
    withColumns,
    withLens,
    type Shown,
  } from "./people-query.js";
  import { sortChoices } from "./people-columns.js";
  import { sortChoiceLabel } from "./people-sort-text.svelte.js";
  import { REVIEW_DAYS, parseDays, parseLens } from "./review-lens.js";

  interface Props {
    open: boolean;
    /** The viewer's views, in their order. */
    views: PeopleViewSummary[];
    /** The most views the viewer may hold, undefined while the views are not read. */
    limit: number | undefined;
    /** The viewer's groups, undefined until they load, for the group filter of a new view. */
    groups: StaffGroup[] | undefined;
    /**
     * Called as a delete starts: the list the delete refreshes may no longer hold the view before
     * it ends.
     */
    onDeleting: (viewId: string) => void;
    /** Called as a delete ends, with whether the view is gone. */
    onDeleted: (viewId: string, gone: boolean) => void;
    /** The review's band edges, which name the band sorts. */
    thresholds?: TenantReviewThresholds;
  }

  let {
    open = $bindable(),
    views,
    limit,
    groups,
    onDeleting,
    onDeleted,
    thresholds,
  }: Props = $props();
  const uid = $props.id();

  /** The view being renamed, by id. */
  let renaming = $state<string | null>(null);
  let name = $state("");
  let busy = $state(false);
  /**
   * Why the last command was refused, shown at the name field of the form that made it or under the
   * list.
   */
  let problem = $state<{ message: string; nameTaken: boolean; atName: boolean } | null>(null);
  let pendingDelete = $state<PeopleView | null>(null);
  /** What a view being made holds, before its first save. Null while the list shows. */
  let draft = $state<Shown | null>(null);
  let draftName = $state("");

  const atLimit = $derived(limit !== undefined && views.length >= limit);
  let nameInput = $state<HTMLElement | null>(null);
  let newButton = $state<HTMLElement | null>(null);
  const draftSort = $derived(draft ? encodeSort(draft.query.sort) : "");
  const flaggedFirst = $derived(!!draft && hasDefaultOrder({ ...draft.query, sort: null }));
  const draftKept = $derived(!!draft && isWorthKeeping(draft));

  $effect(() => {
    if (!open) draft = null;
  });

  async function run(
    failure: string,
    command: () => Promise<unknown>,
    atName = false
  ): Promise<boolean> {
    if (busy) return false;
    busy = true;
    problem = null;
    try {
      await command();
      return true;
    } catch (err) {
      const message = describeSubmitError(err, failure, viewProblemMessages(limit ?? 0));
      problem = { message, nameTaken: isNameTaken(err), atName };
      return false;
    } finally {
      busy = false;
    }
  }

  function startNew() {
    if (atLimit) return;
    problem = null;
    renaming = null;
    draftName = "";
    draft = PLAIN;
    void tick().then(() => nameInput?.focus());
  }

  /** Back to the list, with the focus on the button the draft opened from. */
  function closeDraft() {
    draft = null;
    void tick().then(() => newButton?.focus());
  }

  function filterDraft(filters: PeopleFilter[]) {
    if (draft) draft = { ...draft, query: { ...draft.query, filters } };
  }

  async function create(event: SubmitEvent) {
    event.preventDefault();
    if (!draft || !draftKept || draftName.trim() === "") return;
    const request = viewRequest(draftName, draft);
    if (await run("Could not save the view. Try again.", () => createPeopleView(request), true))
      closeDraft();
  }

  function startRename(view: PeopleView) {
    problem = null;
    renaming = view.id ?? null;
    name = view.name ?? "";
  }

  async function rename(event: SubmitEvent, view: PeopleView) {
    event.preventDefault();
    const viewId = view.id;
    if (!viewId || name.trim() === "") return;
    const request = viewRequest(name, shownOfView(view));
    if (
      await run(
        "Could not rename the view. Try again.",
        () => updatePeopleView({ viewId, request }),
        true
      )
    ) {
      renaming = null;
    }
  }

  async function move(index: number, by: -1 | 1) {
    const ids = views.flatMap((summary) => (summary.view.id ? [summary.view.id] : []));
    const target = index + by;
    if (target < 0 || target >= ids.length) return;
    [ids[index], ids[target]] = [ids[target], ids[index]];
    await run("Could not move the view. Try again.", () => reorderPeopleViews({ viewIds: ids }));
  }

  async function confirmDelete() {
    const viewId = pendingDelete?.id;
    if (!viewId) return;
    onDeleting(viewId);
    const gone = await run("Could not delete the view. Try again.", () => deletePeopleView(viewId));
    if (gone) pendingDelete = null;
    onDeleted(viewId, gone);
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Content
    class="max-h-[85vh] overflow-y-auto sm:max-w-lg"
    data-testid="people-views-manager"
  >
    {#if draft}
      {@const nameProblem = problem?.atName ? problem : null}
      <Dialog.Header>
        <Dialog.Title>New view</Dialog.Title>
        <Dialog.Description>
          A view starts from everyone you follow. It keeps a search, filters, a sort and a lens.
        </Dialog.Description>
      </Dialog.Header>
      <div class="space-y-4" data-testid="people-view-draft">
        <form id="{uid}-new" class="space-y-1" onsubmit={create}>
          <Label for="{uid}-name">Name</Label>
          <Input
            id="{uid}-name"
            maxlength={VIEW_NAME_MAX_LENGTH}
            aria-invalid={nameProblem?.nameTaken ? true : undefined}
            aria-describedby={nameProblem ? `${uid}-name-error` : undefined}
            bind:ref={nameInput}
            bind:value={draftName}
          />
          {#if nameProblem}
            <p id="{uid}-name-error" class="text-sm text-destructive" role="alert">
              {nameProblem.message}
            </p>
          {/if}
        </form>
        <div class="space-y-1">
          <Label for="{uid}-search">Search by name</Label>
          <Input
            id="{uid}-search"
            type="search"
            maxlength={MAX_SEARCH_LENGTH}
            value={draft.query.search}
            oninput={(event) => {
              if (draft)
                draft = { ...draft, query: { ...draft.query, search: event.currentTarget.value } };
            }}
          />
        </div>
        <div class="space-y-1" role="group" aria-labelledby="{uid}-filters">
          <p id="{uid}-filters" class="text-sm font-medium">Filters</p>
          <PeopleFilters filters={draft.query.filters} {groups} onChange={filterDraft} />
        </div>
        <div class="space-y-1" role="group" aria-labelledby="{uid}-lens">
          <p id="{uid}-lens" class="text-sm font-medium">Lens</p>
          <div class="flex flex-wrap items-center gap-2">
            <ToggleGroup.Root
              type="single"
              value={draft.lens}
              onValueChange={(value) => {
                if (draft && value) draft = withLens(draft, parseLens(value), draft.days);
              }}
              variant="segmented"
              size="sm"
              aria-label="Now or review"
            >
              <ToggleGroup.Item value="now">Now</ToggleGroup.Item>
              <ToggleGroup.Item value="review">Review</ToggleGroup.Item>
            </ToggleGroup.Root>
            {#if draft.lens === "review"}
              <ToggleGroup.Root
                type="single"
                value={String(draft.days)}
                onValueChange={(value) => {
                  if (draft && value) draft = { ...draft, days: parseDays(value) };
                }}
                variant="segmented"
                size="sm"
                aria-label="Period"
              >
                {#each REVIEW_DAYS as option (option)}
                  <ToggleGroup.Item value={String(option)}>
                    {plural(option, ["# day", "# days"])}
                  </ToggleGroup.Item>
                {/each}
              </ToggleGroup.Root>
            {/if}
          </div>
        </div>
        <div class="space-y-1">
          <Label for="{uid}-sort">Sort</Label>
          <Select.Root
            type="single"
            value={draftSort}
            onValueChange={(value) => {
              const sort = decodeSort(value);
              if (draft && sort !== undefined)
                draft = { ...draft, query: { ...draft.query, sort } };
            }}
          >
            <Select.Trigger id="{uid}-sort" class="w-64">
              {sortChoiceLabel(draft.query.sort, flaggedFirst, thresholds)}
            </Select.Trigger>
            <Select.Content>
              {#each sortChoices(draft.columns, draft.query.sort) as choice (encodeSort(choice))}
                <Select.Item
                  value={encodeSort(choice)}
                  label={sortChoiceLabel(choice, flaggedFirst, thresholds)}
                />
              {/each}
            </Select.Content>
          </Select.Root>
        </div>
        <div class="space-y-1" role="group" aria-labelledby="{uid}-columns">
          <p id="{uid}-columns" class="text-sm font-medium">Columns</p>
          <PeopleColumnsMenu
            lens={draft.lens}
            columns={draft.columns}
            onChange={(columns) => {
              if (draft) draft = withColumns(draft, columns);
            }}
          />
        </div>
        {#if !draftKept}
          <p class="text-sm text-muted-foreground" data-testid="people-view-draft-empty">
            {nothingToKeepMessage()}
          </p>
        {/if}
      </div>
      <Dialog.Footer>
        <Button type="button" variant="ghost" onclick={closeDraft}>Cancel</Button>
        <Button
          type="submit"
          form="{uid}-new"
          disabled={busy || !draftKept || draftName.trim() === ""}
        >
          Save view
        </Button>
      </Dialog.Footer>
    {:else}
      <Dialog.Header>
        <Dialog.Title>Your views</Dialog.Title>
        <Dialog.Description>
          Only you see your views. The Filter menu shows them in this order.
        </Dialog.Description>
      </Dialog.Header>

      <div class="flex flex-wrap items-center gap-2">
        <Button
          bind:ref={newButton}
          variant="outline"
          size="sm"
          aria-disabled={atLimit ? "true" : undefined}
          aria-describedby={atLimit ? `${uid}-limit` : undefined}
          onclick={startNew}
        >
          <Plus aria-hidden="true" />
          New view
        </Button>
        {#if atLimit && limit !== undefined}
          <p
            id="{uid}-limit"
            class="text-sm text-muted-foreground"
            data-testid="people-views-limit"
          >
            {viewLimitMessage(limit)}
          </p>
        {/if}
      </div>

      {#if views.length === 0}
        <p class="text-sm text-muted-foreground">You have no views.</p>
      {:else}
        <ol class="divide-y" aria-label="Your views">
          {#each views as summary, index (summary.view.id)}
            {@const view = summary.view}
            <li class="py-2" data-testid="people-view-row">
              {#if renaming === view.id}
                {@const renameProblem = problem?.atName ? problem : null}
                <form class="space-y-1" onsubmit={(event) => rename(event, view)}>
                  <div class="flex flex-wrap items-center gap-2">
                    <Input
                      class="min-w-0 flex-1"
                      aria-label="Name of the view"
                      maxlength={VIEW_NAME_MAX_LENGTH}
                      aria-invalid={renameProblem?.nameTaken ? true : undefined}
                      aria-describedby={renameProblem ? "people-view-rename-error" : undefined}
                      bind:value={name}
                    />
                    <Button type="submit" size="sm" disabled={busy || name.trim() === ""}>
                      Save
                    </Button>
                    <Button
                      type="button"
                      variant="ghost"
                      size="sm"
                      onclick={() => (renaming = null)}
                    >
                      Cancel
                    </Button>
                  </div>
                  {#if renameProblem}
                    <p id="people-view-rename-error" class="text-sm text-destructive" role="alert">
                      {renameProblem.message}
                    </p>
                  {/if}
                </form>
              {:else}
                <div class="flex flex-wrap items-center gap-x-1">
                  <span class="min-w-0 grow basis-40 truncate text-sm">{view.name}</span>
                  <div class="ml-auto flex gap-1">
                    <Button
                      variant="ghost"
                      size="icon-sm"
                      aria-label="Move {view.name} up"
                      disabled={busy || index === 0}
                      onclick={() => move(index, -1)}
                    >
                      <ArrowUp class="size-4" aria-hidden="true" />
                    </Button>
                    <Button
                      variant="ghost"
                      size="icon-sm"
                      aria-label="Move {view.name} down"
                      disabled={busy || index === views.length - 1}
                      onclick={() => move(index, 1)}
                    >
                      <ArrowDown class="size-4" aria-hidden="true" />
                    </Button>
                    <Button
                      variant="ghost"
                      size="icon-sm"
                      aria-label="Rename {view.name}"
                      disabled={busy || renaming !== null}
                      onclick={() => startRename(view)}
                    >
                      <Pencil class="size-4" aria-hidden="true" />
                    </Button>
                    <Button
                      variant="ghost"
                      size="icon-sm"
                      aria-label="Delete {view.name}"
                      disabled={busy}
                      onclick={() => {
                        problem = null;
                        pendingDelete = view;
                      }}
                    >
                      <Trash2 class="size-4" aria-hidden="true" />
                    </Button>
                  </div>
                </div>
              {/if}
            </li>
          {/each}
        </ol>
      {/if}

      {#if problem && !problem.atName && !pendingDelete}
        <p class="text-sm text-destructive" role="alert">{problem.message}</p>
      {/if}
    {/if}
  </Dialog.Content>
</Dialog.Root>

<ConfirmDialog
  open={pendingDelete !== null}
  onOpenChange={(next) => {
    if (!next) pendingDelete = null;
  }}
  title="Delete the view {pendingDelete?.name}?"
  confirmLabel="Delete view"
  destructive
  {busy}
  onConfirm={confirmDelete}
>
  {#snippet description()}
    The view goes away from the Filter menu. The people in it and their data do not change.
  {/snippet}
  {#if problem}
    <p class="text-sm text-destructive" role="alert">{problem.message}</p>
  {/if}
</ConfirmDialog>
