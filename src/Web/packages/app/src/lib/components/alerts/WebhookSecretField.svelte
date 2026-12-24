<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";

  interface Props {
    id: string;
    /** The secret typed in and not yet saved. */
    secret: string | undefined;
    hasSecret: boolean | undefined;
    /** Whether the URL the secret belongs to can be changed beside this field. */
    urlShown: boolean;
    onType: (secret: string) => void;
    onRemove: () => void;
  }

  let { id, secret, hasSecret, urlShown, onType, onRemove }: Props = $props();
</script>

<div class="space-y-1.5">
  <Label size="sm" for={id}>Signing secret (optional)</Label>
  <div class="flex items-center gap-2">
    <Input
      {id}
      type="password"
      autocomplete="off"
      size="sm"
      placeholder={hasSecret ? "Saved. Type to replace" : "Shared with your receiver"}
      aria-describedby="{id}-helper"
      value={secret ?? ""}
      oninput={(e: Event & { currentTarget: HTMLInputElement }) => onType(e.currentTarget.value)}
    />
    {#if hasSecret}
      <Button type="button" variant="ghost" size="xs" class="shrink-0" onclick={onRemove}>
        Remove
      </Button>
    {/if}
  </div>
  <p id="{id}-helper" class="text-xs text-muted-foreground">
    Set this to have Nocturne sign each request with an
    <code>X-Nocturne-Signature</code> header your receiver can verify. Leave blank if your receiver
    does not check signatures.{#if hasSecret && urlShown}
      Changing the URL above does not carry the saved secret over. Enter it again.
    {/if}
  </p>
</div>
