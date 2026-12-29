<script lang="ts">
  import { onMount, type Component } from "svelte";
  import DocsProse from "#lib/components/docs/DocsProse.svelte";
  import { useInstallGuide } from "#lib/components/docs/install/guide.svelte.js";
  import type { SharedGuideId } from "#lib/components/docs/install/guide-ids.js";
  import {
    installSections,
    sectionHeading,
  } from "#lib/components/docs/install/install-guides.svelte.js";
  import { installationOf } from "./installations.js";

  interface Props {
    guide: SharedGuideId;
    part: "domain" | "server";
    bodies: Readonly<Record<string, Component>>;
    envTemplate?: string;
  }

  let { guide, part, bodies, envTemplate }: Props = $props();

  // A new guide is a new screen.
  // svelte-ignore state_referenced_locally
  const installation = useInstallGuide(installationOf(guide, envTemplate));
  onMount(() => installation.start());

  const sections = $derived(
    installSections(guide, installation).filter((section) => section.part === part)
  );

  /** A person who leaves this page loses the keys that it made. */
  function openBeside({ target }: MouseEvent) {
    const link = target instanceof Element && target.closest("a");
    if (!link) return;
    link.target = "_blank";
    link.rel = "external noopener noreferrer";
  }
</script>

{#if part === "server" && !installation.host}
  <p class="mt-6">Enter your domain first. The steps then have the commands for it.</p>
{:else}
  <div onclickcapture={openBeside}>
    <DocsProse>
      {#each sections as section (section.id)}
        {@const Body = bodies[section.id]}
        <h2 class="mt-10 mb-3 text-xl font-semibold">{sectionHeading(section)}</h2>
        <Body />
      {/each}
    </DocsProse>
  </div>
{/if}
