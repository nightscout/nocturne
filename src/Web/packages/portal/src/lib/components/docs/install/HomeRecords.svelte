<script lang="ts">
  import CodeBlock from "../CodeBlock.svelte";
  import { requireInstallGuide } from "./guide.svelte.js";

  const guide = requireInstallGuide();
  // @wc-ignore
  const records = $derived(
    `${guide.commandHost}      A   <your public IP address>\n*.${guide.commandHost}    A   <your public IP address>`
  );
</script>

At your domain provider, create two <strong>A</strong> records. Both point at the public IP address
of your home network:
<CodeBlock code={records} class="mt-3" />
