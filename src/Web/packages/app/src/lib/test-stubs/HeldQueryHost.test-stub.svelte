<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import { held } from "#lib/api/held-query.svelte.js";

  type Note = { current: string | undefined };
  type Props = {
    getNote: (id: number) => Note;
    slow: (id: number) => Promise<string>;
    onrun: () => void;
  };

  let { getNote, slow, onrun }: Props = $props();
  let id = $state(1);

  const note = $derived.by(() => {
    onrun();
    return held(getNote(id)).current;
  });
</script>

<Button onclick={() => (id += 1)}>Next</Button>
<svelte:boundary>
  {#if note}<p data-testid="note">{note}</p>{/if}
  {#key note}<p>{note}</p>{/key}
  <p data-testid="slow">{await slow(id)}</p>
  {#snippet pending()}<p>Loading</p>{/snippet}
</svelte:boundary>
