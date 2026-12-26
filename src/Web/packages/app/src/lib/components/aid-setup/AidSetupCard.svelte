<script lang="ts">
  /** The AAPS setups of a range, for a person whose AAPS ever sent one. */
  import { page } from "$app/state";
  import * as Card from "#lib/components/ui/card/index.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { getAidConfigurations } from "#lib/api/generated/aidConfigurations.generated.remote.js";
  import AidSetupHistory from "./AidSetupHistory.svelte";

  /** The range in Unix milliseconds. */
  let { from, to }: { from: number; to: number } = $props();

  const canRead = $derived(satisfiesScope(page.data.effectivePermissions ?? [], "therapy.read"));
  const query = $derived(
    canRead
      ? getAidConfigurations({
          from: new Date(from).toISOString(),
          to: new Date(to).toISOString(),
        })
      : null
  );
  const history = $derived(query?.current);
</script>

{#if query?.error || history?.recorded}
  <Card.Root>
    <Card.Header class="pb-2">
      <Card.Title>AAPS setup</Card.Title>
      <Card.Description>
        The version, plugins, pump and dosing settings that AAPS sent, and when they changed.
      </Card.Description>
    </Card.Header>
    <Card.Content>
      {#if history?.recorded}
        {#key `${from}-${to}`}
          <AidSetupHistory {history} askedFrom={from} />
        {/key}
      {:else}
        <p class="text-sm text-muted-foreground">
          The AAPS setup did not load. Load the page again.
        </p>
      {/if}
    </Card.Content>
  </Card.Root>
{/if}
