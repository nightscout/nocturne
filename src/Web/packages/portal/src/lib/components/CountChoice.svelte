<script lang="ts">
  import { Label } from "@nocturne/ui/ui/label";
  import { Switch } from "@nocturne/ui/ui/switch";
  import { onMount } from "svelte";
  import { counts, setCounts } from "#lib/analytics.js";

  let { onchoose }: { onchoose?: (on: boolean) => void } = $props();

  const uid = $props.id();
  // Unknown until the page runs: the build cannot know the choice of this browser.
  let on = $state<boolean>();
  onMount(() => (on = counts()));

  function choose(next: boolean) {
    setCounts(next);
    on = counts();
    onchoose?.(on);
  }
</script>

<svelte:window onstorage={() => (on = counts())} />

<div class="space-y-2 text-muted-foreground">
  <p>
    The Nocturne project counts visits to this site: which pages people open, how far and how long
    they read, which links, steps and videos they use, and when they copy a command. When you answer
    “Was this helpful?” below a page, it counts the answer and the section of the page. It also
    counts the site that a person came from, their country or region, and the kind of device and
    browser. This shows us what to repair.
  </p>
  <p>
    In the setup guide, it counts which parts people start and finish, when a person first sees
    glucose in Nocturne, about how long that takes, and where a step does not work. Each of these
    counts has the way that you set up Nocturne: new or from Nightscout, and with a provider or on
    your own server. For a step that does not work, it also has the name of one product, for example
    Dexcom.
  </p>
  <p>
    The count never has a name, an address that you enter, a password, the text that you copy, a
    link to your plan or the list of your answers. This site uses no cookies for it.
  </p>
  <p>When you turn it off, counting stops at once.</p>
  <div class={["flex items-center gap-3 pt-2 text-foreground", on === undefined && "invisible"]}>
    <Switch id="{uid}-count" checked={on ?? false} onCheckedChange={choose} />
    <Label for="{uid}-count">Count my visits to this site</Label>
  </div>
</div>
