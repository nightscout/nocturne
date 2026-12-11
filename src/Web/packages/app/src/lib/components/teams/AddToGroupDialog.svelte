<!-- Picks several people or staff for a group and adds them in one change: all of them, or none. -->
<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import * as InputGroup from "#lib/components/ui/input-group/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Search from "@lucide/svelte/icons/search";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { teamProblemMessages } from "#lib/teams/problem-messages.svelte.js";

  /** How many one change may add: TeamsController.MaxGroupAdditions. */
  const MAX_CHOSEN = 200;

  interface Candidate {
    id: string;
    name: string;
  }

  interface Props {
    open: boolean;
    title: string;
    /** Who can still be added, by name. */
    candidates: Candidate[];
    searchLabel: string;
    /** The submit button's text for `count` chosen. */
    submitLabel: (count: number) => string;
    /** The message when adding fails, which adds no one. */
    failure: string;
    add: (ids: string[]) => Promise<unknown>;
  }

  let {
    open = $bindable(false),
    title,
    candidates,
    searchLabel,
    submitLabel,
    failure,
    add,
  }: Props = $props();

  const uid = $props.id();

  let query = $state("");
  let chosen = $state<string[]>([]);
  let running = $state(false);
  let error = $state<string | null>(null);

  const shown = $derived(
    query.trim() === ""
      ? candidates
      : candidates.filter((c) =>
          c.name.toLocaleLowerCase().includes(query.trim().toLocaleLowerCase())
        )
  );

  let wasOpen = false;
  $effect.pre(() => {
    if (open && !wasOpen) {
      query = "";
      chosen = [];
      error = null;
    }
    wasOpen = open;
  });

  function toggle(id: string, on: boolean) {
    chosen = on ? [...chosen, id] : chosen.filter((c) => c !== id);
  }

  async function submit() {
    if (running || chosen.length === 0 || chosen.length > MAX_CHOSEN) return;
    running = true;
    error = null;
    try {
      await add([...chosen]);
      open = false;
    } catch (err) {
      error = describeSubmitError(err, failure, teamProblemMessages());
    } finally {
      running = false;
    }
  }
</script>

<Dialog.Root bind:open={() => open, (next) => (running ? undefined : (open = next))}>
  <Dialog.Content class="flex max-h-[calc(100dvh-2rem)] flex-col sm:max-w-md">
    <Dialog.Header>
      <Dialog.Title>{title}</Dialog.Title>
    </Dialog.Header>
    <form
      class="flex min-h-0 flex-1 flex-col gap-3"
      onsubmit={(e) => {
        e.preventDefault();
        void submit();
      }}
    >
      {#if candidates.length > 6}
        <InputGroup.Root>
          <InputGroup.Addon>
            <Search aria-hidden="true" />
          </InputGroup.Addon>
          <InputGroup.Input
            type="search"
            bind:value={query}
            aria-label={searchLabel}
            placeholder={searchLabel}
          />
        </InputGroup.Root>
      {/if}
      <fieldset class="min-h-0 flex-1 overflow-y-auto border-y" disabled={running}>
        <legend class="sr-only">{title}</legend>
        {#if shown.length === 0}
          <p class="py-3 text-sm text-muted-foreground">No one matches.</p>
        {:else}
          <ul class="divide-y">
            {#each shown as candidate (candidate.id)}
              <li class="flex items-center gap-3 py-2">
                <Checkbox
                  id={`${uid}-${candidate.id}`}
                  checked={chosen.includes(candidate.id)}
                  onCheckedChange={(on: boolean) => toggle(candidate.id, on === true)}
                />
                <label
                  for={`${uid}-${candidate.id}`}
                  class="flex-1 cursor-pointer text-sm select-none max-sm:py-2"
                >
                  {candidate.name}
                </label>
              </li>
            {/each}
          </ul>
        {/if}
      </fieldset>
      {#if chosen.length > MAX_CHOSEN}
        <p class="text-sm text-muted-foreground" role="status">
          You can add no more than {MAX_CHOSEN} at a time. Clear {chosen.length - MAX_CHOSEN} of your
          choices.
        </p>
      {/if}
      {#if error}
        <p class="text-sm text-destructive" role="alert">{error}</p>
      {/if}
      <Dialog.Footer>
        <Button type="button" variant="ghost" disabled={running} onclick={() => (open = false)}
          >Cancel</Button
        >
        <Button
          type="submit"
          disabled={running || chosen.length === 0 || chosen.length > MAX_CHOSEN}
        >
          {#if running}
            <Loader2 class="animate-spin" aria-hidden="true" />
          {/if}
          {submitLabel(chosen.length)}
        </Button>
      </Dialog.Footer>
    </form>
  </Dialog.Content>
</Dialog.Root>
