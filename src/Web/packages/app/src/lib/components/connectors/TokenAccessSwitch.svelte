<script lang="ts">
  import type { Snippet } from "svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { getScopeOptions } from "#lib/api/generated/directGrants.generated.remote.js";

  interface Props {
    label: string;
    /** What the token gets when this is on. A user who cannot give all of it cannot turn it on. */
    scopes: string[];
    checked: boolean;
    disabled?: boolean;
    children: Snippet;
  }

  let { label, scopes, checked = $bindable(), disabled = false, children }: Props = $props();

  const uid = $props.id();
  const options = getScopeOptions();
  const delegable = $derived(options.current?.delegableScopes);
  const allowed = $derived(
    delegable !== undefined && scopes.every((scope) => delegable.includes(scope))
  );
</script>

<div class="flex items-start justify-between gap-4">
  <div class="space-y-0.5 min-w-0">
    <Label for={uid}>{label}</Label>
    <div id="{uid}-text" class="text-muted-foreground space-y-1 text-sm">
      {#if delegable !== undefined && !allowed}
        <p class="text-foreground">
          You cannot give this access, because your own access does not include it.
        </p>
      {:else if delegable === undefined && options.error}
        <p class="text-destructive">Could not load your access.</p>
      {/if}
      <p>{@render children()}</p>
    </div>
    {#if delegable === undefined && options.error}
      <Button
        variant="outline"
        size="sm"
        class="mt-1"
        onclick={() => void options.refresh().catch(() => {})}
      >
        Try again
      </Button>
    {/if}
  </div>
  <Switch id={uid} aria-describedby="{uid}-text" bind:checked disabled={disabled || !allowed} />
</div>
