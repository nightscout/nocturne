<script lang="ts">
  import { Label } from "@nocturne/ui/ui/label";
  import { Switch } from "@nocturne/ui/ui/switch";
  import { onMount } from "svelte";
  import { PLAUSIBLE_ENABLED, counts, setCounts } from "#lib/analytics.js";
  import { guide } from "./guide.svelte.js";

  const uid = $props.id();
  // The build cannot know the choice of this browser.
  let on = $state(true);
  onMount(() => (on = counts()));

  function choose(next: boolean) {
    setCounts(next);
    on = counts();
    if (on) guide.countOn();
    else guide.forgetTimes();
  }
</script>

{#if PLAUSIBLE_ENABLED}
  <details class="text-sm noscript:hidden">
    <summary
      class="w-fit cursor-pointer rounded-sm py-2 text-muted-foreground hover:text-foreground"
    >
      What this site counts
    </summary>
    <div class="mt-2 max-w-prose space-y-2 text-muted-foreground">
      <p>
        The Nocturne project counts visits to this site. In the guide, it counts which parts people
        start and finish, when a person first sees glucose in Nocturne, about how long that takes,
        and where a step does not work. This shows us what to repair.
      </p>
      <p>
        Each count of the guide has the way that you set up Nocturne: new or from Nightscout, and
        with a provider or on your own server. For a step that does not work, it also has the name
        of one product, for example Dexcom.
      </p>
      <p>
        The count never has a name, an address, a password, a link to your plan or the list of your
        answers. This site uses no cookies for it.
      </p>
      <div class="flex items-center gap-3 pt-2 text-foreground">
        <Switch id="{uid}-count" checked={on} onCheckedChange={choose} />
        <Label for="{uid}-count">Count my visits to this site</Label>
      </div>
    </div>
  </details>
{/if}
