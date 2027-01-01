<script lang="ts">
  import type { Snippet } from "svelte";
  import ChoiceOnly from "../choice/ChoiceOnly.svelte";
  import { hosting as choice, type Hosting } from "./hosting.svelte.js";

  interface Props {
    /** The path this content is for. */
    hosting: Hosting;
    children: Snippet;
  }

  let { hosting, children }: Props = $props();
</script>

<ChoiceOnly
  {choice}
  values={hosting}
  label={hosting === "managed" ? "Managed service" : "Self-host"}
  {children}
/>
