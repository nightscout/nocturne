<script lang="ts">
  import { resolve } from "$app/paths";
  import { Button } from "@nocturne/ui/ui/button";
  import { PLAUSIBLE_ENABLED } from "#lib/analytics.js";
  import CountNote from "./CountNote.svelte";
  import GuideHeading from "./GuideHeading.svelte";
  import SetupPicture from "./SetupPicture.svelte";
  import { open } from "./open.js";
  import { productGuides } from "./product-guides.js";

  const GUIDES = [
    { href: resolve("/docs/getting-started"), title: "Quick start" },
    { href: resolve("docs/migrating-from-nightscout"), title: "Migrating from Nightscout" },
    { href: resolve("/docs/managed-service"), title: "Managed service providers" },
    { href: resolve("/docs/installation"), title: "Installation guide" },
    { href: resolve("docs/sharing"), title: "Share your data" },
  ];

  const products = $derived(productGuides());
  const GROUPS = $derived([
    { title: "Apps and accounts that send data", guides: products.sources },
    { title: "Places to see your data", guides: products.views },
    { title: "Places to get alerts", guides: products.alerts },
  ]);
</script>

{#snippet guides()}
  <ul class="mt-3 list-none space-y-1 p-0">
    {#each GUIDES as { href, title } (href)}
      <li>
        <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- href is resolve()d in GUIDES -->
        <a {href} class="inline-block py-1 underline underline-offset-4">{title}</a>
      </li>
    {/each}
  </ul>
  <!-- Two names can be the same words in a translation, so the keys are not text. -->
  {#each GROUPS as { title, guides } (guides)}
    <h2 class="mt-6 text-sm font-semibold text-foreground">{title}</h2>
    <ul class="mt-1 flex max-w-prose list-none flex-wrap gap-x-5 p-0">
      {#each guides as guide (guide)}
        <li>
          <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- the products hold resolved addresses -->
          <a href={guide.href} class="inline-block py-1 underline underline-offset-4">
            {guide.name}
          </a>
        </li>
      {/each}
    </ul>
  {/each}
{/snippet}

<div
  class="grid grid-cols-1 items-center gap-12 py-8 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-16"
>
  <div>
    <GuideHeading size="lead">Set up Nocturne, one step at a time</GuideHeading>
    <p class="mt-4 max-w-prose text-lead text-muted-foreground">
      Tell the guide what you use now. It makes a plan for you and shows you each step.
    </p>
    <div class="mt-8 noscript:hidden">
      <Button size="cta" onclick={() => open({ kind: "question", id: "who" })}>Start</Button>
    </div>
    <ul class="mt-10 max-w-prose list-none space-y-3 p-0 text-sm text-muted-foreground">
      <li>You can stop at any time. This browser keeps your place.</li>
      <li>
        Your answers stay in this browser.
        {#if PLAUSIBLE_ENABLED}Below, you can read what this site counts.{/if}
      </li>
      <li>Your sensor, pump and their alarms stay on. Nothing changes until you do a step.</li>
    </ul>
    <!-- Without JavaScript the list is open, because the guide itself cannot start. -->
    <noscript>
      <p class="mt-8 text-foreground">
        This guide needs JavaScript. These pages have the same steps:
      </p>
      {@render guides()}
    </noscript>
    <details class="mt-10 text-sm noscript:hidden">
      <summary class="w-fit cursor-pointer rounded-sm text-muted-foreground hover:text-foreground">
        Read the guides instead
      </summary>
      {@render guides()}
    </details>
    <div class="mt-4"><CountNote /></div>
  </div>
  <div class="hidden lg:block">
    <SetupPicture />
  </div>
</div>
