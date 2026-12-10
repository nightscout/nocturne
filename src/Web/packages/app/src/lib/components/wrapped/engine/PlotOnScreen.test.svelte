<!-- A box that names its formation through `use:plot`, as a slide does, for a test to change the formation. -->
<script lang="ts">
  import { plot, type Build } from "./dot-field.svelte.js";

  let { slide, build }: { slide: object; build: Build } = $props();
</script>

<div use:plot={{ slide, build }}></div>
