<script lang="ts">
  import CodeBlock from "#lib/components/docs/CodeBlock.svelte";
  import guideValues from "#lib/release/helm/guide-values.yaml?raw";
  import { SITE_PLACEHOLDER } from "../site/site-address.js";
  import { docsSite } from "../site/site.svelte.js";

  const values = $derived(guideValues.replaceAll(SITE_PLACEHOLDER, docsSite.shown));
</script>

<CodeBlock code={values} />
