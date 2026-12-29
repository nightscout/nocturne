<script lang="ts">
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import { untrack } from "svelte";
  import { Button, type ButtonVariant } from "@nocturne/ui/ui/button";
  import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";

  interface Props {
    label: string;
    /** A page of the person's own Nocturne. */
    path: string;
    variant?: ButtonVariant;
    /** Off where the screen already has the field: a page can have only one. */
    field?: boolean;
  }

  let { label, path, variant = "default", field = true }: Props = $props();

  // Read one time: a part of an address can be a valid one, and the field must not go away then.
  const asks = untrack(() => field && docsSite.host === null);
</script>

{#if asks}
  <div class="w-full max-w-sm">
    <p class="mb-3 text-sm text-muted-foreground">
      Enter the address of your site. The button then opens the correct page.
    </p>
    <DocsSiteField />
  </div>
{/if}
{#if docsSite.host}
  <Button
    size="cta"
    {variant}
    href="https://{docsSite.host}{path}"
    target="_blank"
    rel="external noopener noreferrer"
  >
    {label}
    <ExternalLink aria-hidden="true" />
  </Button>
{:else}
  <Button size="cta" {variant} disabled>{label}</Button>
{/if}
