<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { guide, type StepPlace } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./screens.js";
  import SiteButton from "./SiteButton.svelte";

  interface Props {
    place: StepPlace;
    app: string;
    /** Everyone moved, so the part can continue. */
    onmoved: () => void;
  }

  let { place, app, onmoved }: Props = $props();

  function leave() {
    guide.setAside(place.chapter);
    open({ kind: "map" });
  }
</script>

<GuideHeading>Move the other people first</GuideHeading>
<div class="mt-4 max-w-prose space-y-2 text-muted-foreground">
  <p>
    Nothing changed yet. {app} still sends its data to Nightscout, so the number there is up to
    date.
  </p>
  <p>
    Invite each person to Nocturne and make sure that they see glucose there. In a clock or an app,
    enter your Nocturne address.
  </p>
</div>
<div class="mt-6 flex flex-wrap items-start gap-2">
  <SiteButton label="Invite them to Nocturne" path="/setup/sharing" />
  <Button size="cta" variant="outline" onclick={leave}>Leave {app} on Nightscout for now</Button>
</div>
<div class="mt-6">
  <Button variant="subtle" size="inline" class="min-h-11" onclick={onmoved}>
    Everyone has moved
  </Button>
</div>
