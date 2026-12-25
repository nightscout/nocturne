<!--
  The front and the back of the body with one shape for each zone, filled by the state the API gives
  it. The shapes are for a pointer: a page with a map also offers its zones as a list, which a
  keyboard reaches.
-->
<script lang="ts">
  import { SiteZoneState, type BodySite, type SiteZone } from "#lib/api/index.js";
  import { cn } from "#lib/utils/index.js";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import {
    BODY_HALF,
    BODY_VIEWS,
    FIGURE,
    HEAD,
    MIRROR,
    ZONE_SHAPES,
    centerOf,
    type BodyView,
  } from "./body-map";
  import { zoneLabel, zoneStateLabel } from "./site-labels.svelte";
  import { ZONE_STATE_FILL, ZONE_STATES } from "./zone-state-style";

  interface Props {
    /** The zones to draw. One that is left out is a plain part of the figure. */
    zones: SiteZone[];
    selected?: BodySite | null;
    suggested?: BodySite;
    onSelect?: (zone: BodySite) => void;
    class?: string;
  }

  let { zones, selected = null, suggested, onSelect, class: className }: Props = $props();

  const id = $props.id();
  const byZone = $derived(new Map(zones.map((zone) => [zone.zone, zone])));
  const shownStates = $derived(
    ZONE_STATES.filter((state) => zones.some((zone) => zone.state === state))
  );

  const viewLabel = (view: BodyView) => (view === "front" ? "Front" : "Back");

  function describe(zone: SiteZone): string {
    const name = zoneLabel(zone.zone!);
    if (!zone.state) return name;
    if (zone.restingUntilMills != null) {
      return `${name}: resting until ${formatMediumDate(zone.restingUntilMills)}`;
    }
    return `${name}: ${zoneStateLabel(zone.state)}`;
  }
</script>

<div class={cn("space-y-3", className)} data-testid="body-map">
  <div class="mx-auto grid max-w-md grid-cols-2 gap-2">
    {#each BODY_VIEWS as view (view)}
      <figure class="space-y-1">
        <svg
          viewBox="0 0 {FIGURE.width} {FIGURE.height}"
          class="h-auto w-full touch-manipulation"
          role="group"
          aria-label={viewLabel(view)}
        >
          <defs>
            <pattern
              id="{id}-{view}-stripes"
              width="6"
              height="6"
              patternUnits="userSpaceOnUse"
              patternTransform="rotate(45)"
            >
              <rect width="2" height="6" class="fill-background/70" />
            </pattern>
          </defs>
          <g class="fill-muted stroke-muted" stroke-width="0.5">
            <path d={BODY_HALF} />
            <path d={BODY_HALF} transform={MIRROR} />
            <ellipse {...HEAD} />
          </g>
          {#each ZONE_SHAPES.filter((shape) => shape.view === view) as shape (shape.zone)}
            {@const zone = byZone.get(shape.zone)}
            {#if zone}
              {@const transform = shape.mirrored ? MIRROR : undefined}
              {@const empty = !zone.state || zone.state === SiteZoneState.NotUsed}
              <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
              <g
                role={onSelect ? "button" : "img"}
                aria-label={describe(zone)}
                aria-pressed={onSelect ? selected === shape.zone : undefined}
                tabindex="-1"
                class={cn("outline-none", onSelect && "cursor-pointer hover:opacity-80")}
                onclick={() => onSelect?.(shape.zone)}
                onkeydown={(event) => {
                  if (event.key === "Enter" || event.key === " ") onSelect?.(shape.zone);
                }}
                data-zone={shape.zone}
                data-state={zone.state}
              >
                <title>{describe(zone)}</title>
                <path
                  d={shape.d}
                  {transform}
                  class={ZONE_STATE_FILL[zone.state ?? SiteZoneState.NotUsed]}
                  stroke-width="1"
                  stroke-linejoin="round"
                  stroke-dasharray={empty ? "3 2" : undefined}
                />
                {#if zone.state === SiteZoneState.Resting}
                  <path d={shape.d} {transform} fill="url(#{id}-{view}-stripes)" />
                {/if}
                {#if selected === shape.zone}
                  <path
                    d={shape.d}
                    {transform}
                    class="fill-none stroke-foreground"
                    stroke-width="3"
                    stroke-linejoin="round"
                    data-testid="selected-zone"
                  />
                {/if}
                {#if suggested === shape.zone}
                  {@const [x, y] = centerOf(shape)}
                  <circle
                    cx={x}
                    cy={y}
                    r="5"
                    class="fill-background stroke-foreground"
                    stroke-width="2.5"
                    data-testid="suggested-zone"
                  />
                {/if}
              </g>
            {/if}
          {/each}
        </svg>
        <figcaption class="text-center text-xs text-muted-foreground">{viewLabel(view)}</figcaption>
      </figure>
    {/each}
  </div>

  {#if shownStates.length > 0}
    <ul class="flex flex-wrap justify-center gap-x-4 gap-y-1 text-xs text-muted-foreground">
      {#each shownStates as state (state)}
        <li class="flex items-center gap-1.5">
          <svg viewBox="0 0 16 16" class="size-3.5" aria-hidden="true">
            <rect
              x="1"
              y="1"
              width="14"
              height="14"
              rx="3"
              class={ZONE_STATE_FILL[state]}
              stroke-dasharray={state === SiteZoneState.NotUsed ? "3 2" : undefined}
            />
            {#if state === SiteZoneState.Resting}
              <rect x="1" y="1" width="14" height="14" rx="3" fill="url(#{id}-front-stripes)" />
            {/if}
          </svg>
          {zoneStateLabel(state)}
        </li>
      {/each}
      {#if suggested}
        <li class="flex items-center gap-1.5">
          <svg viewBox="0 0 16 16" class="size-3.5" aria-hidden="true">
            <circle
              cx="8"
              cy="8"
              r="5"
              class="fill-background stroke-foreground"
              stroke-width="2.5"
            />
          </svg>
          Suggested
        </li>
      {/if}
    </ul>
  {/if}
</div>
