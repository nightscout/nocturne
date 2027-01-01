<!--
  The link that opens a person, around their name. It stretches over its row (the nearest positioned ancestor, which
  ROW_ITEM makes the row), so the whole row is one target while each cell stays a cell of the table. The stretch is a
  ::before, so a positioned element in the row, the name included, paints above it: a chart takes pointer-events-none
  so a click on it opens the person, and an element whose title must show on hover (the name, an icon) is made
  relative, so it takes the hover.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import type { TenantOverviewItem } from "@nocturne/api-client";
  import { getPersonSelection } from "./person-selection.js";

  interface Props {
    person: TenantOverviewItem;
    class?: string;
    children: Snippet;
  }

  const { person, class: className = "", children }: Props = $props();

  const selection = getPersonSelection();
  const selected = $derived(person.slug != null && selection.selectedSlug === person.slug);

  // A modified click or a middle click opens the same page in a new tab, which opens the person there.
  function onclick(event: MouseEvent) {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) {
      return;
    }
    event.preventDefault();
    selection.select(person);
  }
</script>

<!-- eslint-disable svelte/no-navigation-without-resolve -- the current page's URL with the person set, already resolved -->
<a
  href={selection.hrefFor(person)}
  aria-current={selected ? "true" : undefined}
  data-testid="person-row"
  data-person={person.slug}
  class="block outline-none focus-visible:before:outline-hidden focus-visible:before:-outline-offset-2 before:absolute before:inset-0 focus-visible:before:ring-3 focus-visible:before:ring-inset focus-visible:before:ring-ring {className}"
  {onclick}
>
  {@render children()}
</a>
<!-- eslint-enable svelte/no-navigation-without-resolve -->
