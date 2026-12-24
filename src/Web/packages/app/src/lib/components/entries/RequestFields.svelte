<script lang="ts">
  import type { HTMLInputAttributes } from "svelte/elements";

  type Posted = string | number | boolean;

  interface Props {
    /** The `fields.request` of an update form. */
    fields: unknown;
    /** The request to post. An empty field is left out, which clears it. */
    request: Record<string, Posted | null | undefined>;
  }

  let { fields, request }: Props = $props();

  // A form types each of its fields by name; here the names come from the request.
  const byName = $derived(
    // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- generated form fields read by a name known at run time
    fields as Record<string, { as: (type: "hidden", value: Posted) => HTMLInputAttributes }>
  );
</script>

{#each Object.entries(request) as [name, value] (name)}
  {#if value != null}
    <input {...byName[name].as("hidden", value)} />
  {/if}
{/each}
