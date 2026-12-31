<!--
  A page with the field above a chart: in the last of `columns`, under a strip of page chrome that is
  `chrome` pixels high.
-->
<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import type { GlucoseFieldText } from "#lib/utils/glucose-field-text.svelte.js";
  import GlucoseField from "./GlucoseField.svelte";
  import StickyGlucoseField from "./StickyGlucoseField.svelte";

  interface Props {
    text: GlucoseFieldText;
    columns?: 1 | 3;
    /** The space beside the page that a sidebar takes. */
    sidebar?: number;
    chrome?: number;
    /** The height of a bar above the page that scrolls away, as an alarm. */
    notice?: number;
    /** With the control that a phone has in the field. */
    menu?: boolean;
    rest?: number;
  }

  const {
    text,
    columns = 3,
    sidebar = 0,
    chrome = 0,
    notice = 0,
    menu = false,
    rest = 1600,
  }: Props = $props();
</script>

{#snippet leading()}
  <Button variant="ghost" size="icon" aria-label="Menu">M</Button>
{/snippet}

<div
  class="flex bg-background text-foreground [--app-chrome-top:var(--chrome)]"
  style:--chrome="{chrome}px"
>
  <div class="w-(--sidebar) shrink-0" style:--sidebar="{sidebar}px"></div>
  <div class="min-w-0 flex-1">
    <div class="sticky top-0 z-40 h-(--chrome) bg-primary"></div>
    <div class="h-(--notice)" style:--notice="{notice}px"></div>
    <main class="overflow-x-clip">
      <div class="h-24"></div>
      <div
        class="relative z-30 grid grid-cols-(--columns)"
        style:--columns="repeat({columns}, minmax(0, 1fr))"
      >
        {#if columns === 3}
          <div data-testid="widget">One</div>
          <div data-testid="widget">Two</div>
        {/if}
        <StickyGlucoseField data-testid="sticky">
          <GlucoseField {text} announcement="" leading={menu ? leading : undefined} />
        </StickyGlucoseField>
      </div>
      <div data-testid="below" class="relative h-[500px] bg-card">
        <button class="absolute top-[300px]" data-testid="control">Control</button>
        <h2 id="heading" class="absolute top-[400px]">Heading</h2>
      </div>
      <div class="h-(--rest)" style:--rest="{rest}px"></div>
    </main>
  </div>
</div>
