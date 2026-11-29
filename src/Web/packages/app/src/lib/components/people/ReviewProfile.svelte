<!--
  A person's glucose by hour of the day at row height: the 5th to 95th percentile faint, the 25th to 75th stronger, the
  median as a line, and the target range as two hairlines. Where the 5th percentile or the median is below the range, a
  marker in the low colour shows it, so a low does not rest on colour alone. Hatched when the sensor was worn too little.
-->
<script lang="ts">
  import type { TenantReviewHourlyProfile, TenantReviewThresholds } from "@nocturne/api-client";
  import { Area, Chart, Points, Rule, Spline, Svg } from "layerchart";
  import { textureBackground } from "@nocturne/charts/core";
  import WhenNear from "./WhenNear.svelte";
  import { profileLabel } from "./review-phrases.svelte.js";
  import { PROFILE_Y_DOMAIN, lowMarks, profileRuns, type ProfilePoint } from "./review-profile.js";

  interface Props {
    profile: TenantReviewHourlyProfile;
    thresholds: TenantReviewThresholds;
    /** The period has too little data for its figures to stand for it. */
    limited: boolean;
    class?: string;
  }

  const { profile, thresholds, limited, class: className = "" }: Props = $props();

  const runs = $derived(profileRuns(profile));
  const marks = $derived(lowMarks(runs, thresholds.low ?? PROFILE_Y_DOMAIN[0]));
  const hatch = $derived(limited ? textureBackground("limited-data") : null);
</script>

{#if runs.length > 0}
  <div
    role="img"
    aria-label={profileLabel(profile.lowestMedianHour, profile.highestP95Hour, limited)}
    class="relative {className}"
    data-testid="review-profile"
    data-limited={limited ? "" : undefined}
  >
    <WhenNear class="size-full">
      <Chart
        data={runs.flat()}
        x={(point: ProfilePoint) => point.hour}
        y={(point: ProfilePoint) => point.p50}
        xDomain={[0, 24]}
        yDomain={PROFILE_Y_DOMAIN}
        padding={{ top: 2, bottom: 2, left: 0, right: 0 }}
      >
        <Svg>
          {#if thresholds.low != null}
            <Rule y={thresholds.low} class="stroke-border" stroke-width={1} />
          {/if}
          {#if thresholds.high != null}
            <Rule y={thresholds.high} class="stroke-border" stroke-width={1} />
          {/if}
          {#each runs as run, i (i)}
            <Area data={run} x="hour" y0="p5" y1="p95" class="fill-foreground/10" />
            <Area data={run} x="hour" y0="p25" y1="p75" class="fill-foreground/25" />
            <Spline data={run} x="hour" y="p50" class="fill-none stroke-foreground" stroke-width={1.5} />
          {/each}
          {#if marks.length > 0}
            <Points data={marks} x="hour" y="value" r={2} class="fill-glucose-low stroke-background" stroke-width={0.75} />
          {/if}
        </Svg>
      </Chart>
    </WhenNear>
    {#if hatch}
      <div
        aria-hidden="true"
        class="pointer-events-none absolute inset-0 bg-(image:--hatch) bg-size-(--hatch-size)"
        style:--hatch={hatch.image}
        style:--hatch-size={hatch.size}
      ></div>
    {/if}
  </div>
{/if}
