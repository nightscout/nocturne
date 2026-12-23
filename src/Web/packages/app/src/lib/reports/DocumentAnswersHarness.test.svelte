<script lang="ts">
  import type { RemoteQuery } from "$app/server";
  import { documentAnswers } from "./document-answers.svelte.js";

  let { query, arg }: { query: () => unknown; arg: object | null } = $props();
  const read = documentAnswers().over("read", () => query() as RemoteQuery<string>);
  const answer = $derived(arg && read(arg));
</script>

<output data-testid="shown">{answer?.loading ? "loading" : answer?.current}</output>
<button onclick={() => answer?.refresh()}>Refresh</button>
