<script lang="ts">
  import { resolve } from "$app/paths";
  import { ConfirmationBackground } from "water-ui";
  import Content from "../../content/docs/index.svx";
  import GuideRow from "#lib/components/docs/GuideRow.svelte";
  import SetupGuideRow from "#lib/components/docs/SetupGuideRow.svelte";
  import SupportNocturne from "#lib/components/docs/SupportNocturne.svelte";
  import HostingPicker from "#lib/components/docs/hosting/HostingPicker.svelte";
  import { hosting, type Hosting } from "#lib/components/docs/hosting/hosting.svelte.js";

  // A guide with no `hosting` applies to both.
  const GUIDES: { href: string; title: string; desc: string; hosting?: Hosting }[] = [
    {
      href: resolve("/docs/getting-started"),
      title: "Quick start",
      desc: "Get up and running with Nocturne in just a few minutes.",
    },
    {
      href: resolve("/docs/managed-service"),
      title: "Managed service",
      desc: "Providers that run Nocturne for you. Sign up and get your own site, with no server to look after.",
      hosting: "managed",
    },
    {
      href: resolve("/docs/installation"),
      title: "Installation guide",
      desc: "Step-by-step guides for deploying Nocturne with the install script, Docker Compose, Portainer, and more.",
      hosting: "self-host",
    },
    {
      href: resolve("/docs/[...slug]", { slug: "configuration" }),
      title: "Configuration guide",
      desc: "The environment variables of your instance: domain, database, secrets, telemetry, and chat bots.",
      hosting: "self-host",
    },
    {
      href: resolve("/scalar"),
      title: "API reference",
      desc: "Interactive API documentation powered by Scalar. Explore endpoints, test requests, and integrate with Nocturne.",
    },
  ];
</script>

<div class="max-w-3xl">
  <Content />

  <HostingPicker />

  <SetupGuideRow />
  <ul class="not-prose m-0 p-0 list-none border-t border-border">
    {#each GUIDES.filter((guide) => hosting.shows(guide.hosting)) as guide (guide.href)}
      <li class="border-b border-border">
        <GuideRow href={guide.href} title={guide.title} desc={guide.desc} />
      </li>
    {/each}
  </ul>

  <SupportNocturne />

  <p class="mt-12 text-sm text-muted-foreground">
    The documentation is still growing. If a guide you need is missing, check back soon or
    contribute one on GitHub.
  </p>

  <div
    class="relative mt-4 h-8 w-24 overflow-hidden sm:h-10 sm:w-[120px] dark:hidden"
    aria-hidden="true"
  >
    <ConfirmationBackground palette="moss" motion="auto" autoplay="once" />
  </div>
</div>
