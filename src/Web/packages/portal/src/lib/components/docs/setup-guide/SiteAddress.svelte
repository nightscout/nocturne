<script lang="ts">
  import { tick, untrack } from "svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import CopyLine from "./CopyLine.svelte";
  import { guide } from "./guide.svelte.js";

  interface Props {
    /** The person looks for help. */
    help?: boolean;
  }

  let { help = false }: Props = $props();

  // Read one time: a part of an address can be a valid one, and the field must not go away then.
  let asks = $state(untrack(() => docsSite.host === null));

  async function change() {
    asks = true;
    await tick();
    docsSite.field?.focus();
  }
</script>

<!-- The address of the person's site, to copy, or the field for it when the guide does not know it. -->
<div class="mt-6 max-w-prose space-y-4 print:hidden">
  {#if asks}<DocsSiteField class="max-w-sm" />{/if}
  {#if guide.site}
    <CopyLine label="The address of your Nocturne site" text={guide.site} />
  {/if}
  {#if help && guide.stepReader.hosting !== "hosted"}
    <!-- The bare domain answers only while the server has one site, and the guide cannot know the name of a site. -->
    <p class="text-sm text-muted-foreground">
      If your own server has more than one site, put the name of your site before the domain, for
      example https://myfamily.example.com.
    </p>
  {/if}
  {#if !asks}
    <Button variant="subtle" size="inline" class="min-h-11" onclick={change}>
      Change the address
    </Button>
  {/if}
</div>
