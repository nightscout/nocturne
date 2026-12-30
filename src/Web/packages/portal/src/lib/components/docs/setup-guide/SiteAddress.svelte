<script lang="ts">
  import { untrack } from "svelte";
  import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import CopyLine from "./CopyLine.svelte";
  import { guide } from "./guide.svelte.js";

  // Read one time: a part of an address can be a valid one, and the field must not go away then.
  const asks = untrack(() => docsSite.host === null);
</script>

<!-- The address of the person's site, to copy, or the field for it when the guide does not know it. -->
<div class="mt-6 max-w-prose space-y-4 print:hidden">
  {#if asks}<DocsSiteField class="max-w-sm" />{/if}
  {#if guide.stepReader.site}
    <CopyLine label="The address of your Nocturne site" text={guide.stepReader.site} />
  {/if}
</div>
