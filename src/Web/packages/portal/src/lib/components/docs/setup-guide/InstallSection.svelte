<script lang="ts">
  import type { Component } from "svelte";
  import DocsProse from "#lib/components/docs/DocsProse.svelte";
  import { useInstallGuide } from "#lib/components/docs/install/guide.svelte.js";
  import type { SharedGuideId } from "#lib/components/docs/install/guide-ids.js";
  import { installationOf } from "./installations.svelte.js";

  interface Props {
    guide: SharedGuideId;
    body: Component;
    envTemplate?: string;
  }

  let { guide, body: Body, envTemplate }: Props = $props();

  // A new guide is a new screen.
  // svelte-ignore state_referenced_locally
  useInstallGuide(installationOf(guide, envTemplate));

  /** A person who leaves this page loses the keys that it made. */
  function openBeside({ target }: MouseEvent) {
    const link = target instanceof Element && target.closest("a");
    if (!link) return;
    link.target = "_blank";
    link.rel = "external noopener noreferrer";
  }
</script>

<div class="mt-6" onclickcapture={openBeside}>
  <DocsProse><Body /></DocsProse>
</div>
