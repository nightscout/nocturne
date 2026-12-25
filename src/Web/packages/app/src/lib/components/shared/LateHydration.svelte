<!--
  A component that is costly to hydrate and complete as the server drew it, such as a chart. The
  server's markup stays as it is while the page goes live, then the component replaces it, at once if
  its props change.
-->
<script lang="ts" generics="Props extends object">
  import { getAllContexts, onMount, type Component } from "svelte";
  import { stillMarkup } from "#still-markup";
  import { afterHydration, isHydrated } from "#lib/utils/after-hydration.js";

  interface LateProps {
    component: Component<Props>;
    props: NoInfer<Props>;
  }

  const { component: Live, props: liveProps }: LateProps = $props();
  const id = $props.id();

  let live = $state(isHydrated());
  // svelte-ignore state_referenced_locally
  const still = live ? "" : stillMarkup(Live, liveProps, getAllContexts(), id);

  onMount(() => (live ? undefined : afterHydration(() => (live = true))));

  let propsRead = false;
  $effect(() => {
    if (live) return;
    Object.values(liveProps);
    if (propsRead) live = true;
    propsRead = true;
  });
</script>

{#if live}
  <Live {...liveProps} />
{:else}
  <!-- eslint-disable-next-line svelte/no-unused-svelte-ignore -- a warning of the running app, which the rule does not know -->
  <!-- svelte-ignore hydration_html_changed -->
  <!-- eslint-disable-next-line svelte/no-at-html-tags -- the server's own render of the component, no user input -->
  {@html still}
{/if}
