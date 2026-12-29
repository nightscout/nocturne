<script lang="ts">
  import CodeBlock from "#lib/components/docs/CodeBlock.svelte";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import guideValues from "#lib/release/helm/guide-values.yaml?raw";

  // The file's domain is the placeholder of the docs, in two parts so that the build leaves it alone.
  const values = $derived(
    guideValues.replaceAll(["nocturne", "example.com"].join("."), docsSite.shown)
  );
</script>

<CodeBlock code={values} />
