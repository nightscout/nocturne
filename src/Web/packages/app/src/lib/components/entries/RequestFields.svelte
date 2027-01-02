<script lang="ts">
  import type { HTMLInputAttributes } from "svelte/elements";

  type Posted = string | number | boolean;

  interface Props {
    /** The `fields.request` of an update form. */
    fields: unknown;
    /** The request to post. An empty field is left out, which clears it. */
    request: Record<string, Posted | string[] | null | undefined>;
  }

  let { fields, request }: Props = $props();

  // A form types each of its fields by name; here the names come from the request.
  interface Field {
    as: (type: "hidden", value: Posted) => HTMLInputAttributes;
    [item: number]: Field;
  }
  const byName = $derived(
    // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- generated form fields read by a name known at run time
    fields as Record<string, Field>
  );
</script>

{#each Object.entries(request) as [name, value] (name)}
  {#if Array.isArray(value)}
    {#each value as item, i (item)}
      <input {...byName[name][i].as("hidden", item)} />
    {/each}
  {:else if value != null}
    <input {...byName[name].as("hidden", value)} />
  {/if}
{/each}
