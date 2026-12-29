<script lang="ts">
  import "../app.css";
  import SiteHeader from "#lib/components/SiteHeader.svelte";
  import Seo from "#lib/components/Seo.svelte";
  import SiteFooter from "#lib/components/SiteFooter.svelte";
  import { afterNavigate } from "$app/navigation";
  import { trackPageview } from "#lib/analytics.js";

  let { children } = $props();

  // Fires after the initial load as well, so the manual tracker needs no mount hook.
  afterNavigate(({ from, to }) => {
    if (to) trackPageview(from?.url, to.url);
  });
</script>

<Seo />

<div class="min-h-screen flex flex-col bg-linear-to-br from-background via-background to-primary/5">
  <SiteHeader />

  <main class="flex-1">
    {@render children()}
  </main>

  <SiteFooter />
</div>
