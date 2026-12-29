<script lang="ts">
  import type { Component } from "svelte";
  import { requireInstallGuide } from "./guide.svelte.js";
  import type { SharedGuideId } from "./guide-ids.js";
  import { installSections } from "./install-guides.svelte.js";
  import StepHeading from "./StepHeading.svelte";

  interface Props {
    id: SharedGuideId;
    bodies: Readonly<Record<string, Component>>;
    /** What comes before the bar with the steps, or what comes after it. */
    place: "above-bar" | "below-bar";
  }

  let { id, bodies, place }: Props = $props();

  const guide = requireInstallGuide();
  const sections = $derived(
    installSections(id, guide).filter(
      (section) =>
        !section.onlyInSetupGuide && (section.id === "before-you-start") === (place === "above-bar")
    )
  );
</script>

{#each sections as section (section.id)}
  {@const Body = bodies[section.id]}
  {#if section.step}
    <StepHeading id={section.id} installStep={section.installStep}>
      Step {section.step}: {section.title}
    </StepHeading>
  {:else}
    <h2 id={section.id} class="text-2xl font-bold mt-8 mb-4 scroll-mt-36">{section.title}</h2>
  {/if}
  <Body />
{/each}
