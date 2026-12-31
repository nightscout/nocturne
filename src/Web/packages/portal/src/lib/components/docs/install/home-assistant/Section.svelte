<script lang="ts">
  import type { Component } from "svelte";
  import { bodies } from "./bodies.js";
  import Kinds from "./kinds.svx";
  import Needs from "./needs.svx";

  interface Props {
    /** The id of the section, as its heading has it. */
    id: string;
  }

  let { id }: Props = $props();

  // The page has its heading between these two.
  const parts: Readonly<Record<string, Component>> = { ...bodies, kinds: Kinds, needs: Needs };

  const Body = $derived(parts[id]);
</script>

<!-- The page imports this one, because a page that a person can contribute to imports no markdown. -->
<Body />
