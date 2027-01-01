<script lang="ts">
  import { resolve } from "$app/paths";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import SetupGuideRow from "#lib/components/docs/SetupGuideRow.svelte";
  import SystemRequirements from "#lib/components/docs/SystemRequirements.svelte";
  import { track } from "#lib/analytics.js";
  import InstallGuideFinder from "#lib/components/docs/install/InstallGuideFinder.svelte";
  import HostingPicker from "#lib/components/docs/hosting/HostingPicker.svelte";

  const PLATFORMS = [
    {
      id: "install-script",
      href: resolve("/docs/installation/install-script"),
      logo: "/logos/nocturne.png",
      title: "Install script",
      desc: "Recommended. One script installs Docker and Nocturne on a Linux server, VPS, or Raspberry Pi. You do not need to know Docker.",
    },
    {
      id: "docker-compose",
      href: resolve("/docs/installation/docker-compose"),
      logo: "/logos/docker-compose.png",
      title: "Docker Compose",
      desc: "Do the same steps by hand with Docker Compose. Use this guide for your own reverse proxy or a host directory for the database.",
    },
    {
      id: "podman",
      href: resolve("/docs/[...slug]", { slug: "installation/podman" }),
      logo: "/logos/podman.svg",
      title: "Podman",
      desc: "Run the Docker Compose bundle on Podman, with or without root.",
    },
    {
      id: "portainer",
      href: resolve("/docs/installation/portainer"),
      logo: "/logos/portainer.jpg",
      title: "Portainer",
      desc: "Deploy using the Portainer web interface. Great for managing your stack visually without SSH access.",
    },
    {
      id: "oracle-cloud",
      href: resolve("/docs/installation/oracle-cloud"),
      logo: "/logos/oracle.svg",
      title: "Oracle Cloud",
      desc: "No server yet? One command in the browser makes a free one and runs the install script on it. No SSH or Docker knowledge needed.",
    },
    {
      id: "proxmox",
      href: resolve("/docs/[...slug]", { slug: "installation/proxmox" }),
      logo: "/logos/proxmox.svg",
      title: "Proxmox VE",
      desc: "One command in the shell of a Proxmox VE node makes a container and installs Nocturne in it. Nocturne then updates itself. Run the command again to repair it.",
    },
    {
      id: "home-assistant",
      href: resolve("/docs/[...slug]", { slug: "installation/home-assistant" }),
      logo: "/logos/home-assistant.png",
      title: "Home Assistant",
      desc: "Install Nocturne as an app on Home Assistant OS. Home Assistant backups include its data.",
    },
    {
      id: "kubernetes",
      href: resolve("/docs/[...slug]", { slug: "installation/kubernetes" }),
      logo: "/logos/kubernetes.svg",
      title: "Kubernetes",
      desc: "Install the Helm chart on a cluster that you already operate, with your own PostgreSQL database.",
    },
    {
      id: "byo-postgres",
      href: resolve("/docs/installation/byo-postgres"),
      logo: "/logos/postgresql.svg",
      title: "Bring your own PostgreSQL",
      desc: "Use a managed PostgreSQL service (RDS, Cloud SQL, Supabase, Neon) or an existing shared database instance. Requires a one-time role bootstrap.",
    },
    {
      id: "reverse-proxy",
      href: resolve("docs/installation/reverse-proxy"),
      logo: "/logos/nginx.svg",
      title: "Bring your own reverse proxy",
      desc: "Terminate TLS with nginx, Traefik, or an existing edge instead of the bundled Caddy. Covers the forwarded headers Nocturne requires.",
    },
  ];
</script>

<div class="max-w-3xl">
  <h1 class="text-4xl font-bold tracking-tight mb-4">Installation guide</h1>
  <p class="text-lg text-muted-foreground mb-8">
    These guides are for when you run Nocturne on your own server. If you have a Linux server, use
    the install script. The other guides are for a server that you do not have yet, or for a setup
    that you manage yourself. All methods use the same Docker images and configuration.
  </p>

  <SetupGuideRow class="mb-8 border-b" />

  <HostingPicker current="self-host" />

  <h2 class="text-2xl font-bold mt-8 mb-2">Where will Nocturne run?</h2>
  <p class="text-muted-foreground mb-4">
    Select one to get the guide for it. All the guides are in the list below.
  </p>
  <InstallGuideFinder guides={PLATFORMS} />

  <h2 class="text-2xl font-bold mt-8 mb-4">System requirements</h2>
  <SystemRequirements />

  <h2 class="text-2xl font-bold mt-8 mb-4">Choose your platform</h2>
  <ul class="not-prose m-0 p-0 list-none border-t border-border">
    {#each PLATFORMS as platform (platform.title)}
      <li class="border-b border-border">
        <!-- eslint-disable svelte/no-navigation-without-resolve -- platform.href is resolve()d in PLATFORMS -->
        <a
          href={platform.href}
          onclick={() => track("Install Platform", { platform: platform.id })}
          class="group flex items-start gap-4 py-5 no-underline text-inherit"
        >
          <img
            src={platform.logo}
            alt=""
            class="size-8 rounded-md object-contain shrink-0 mt-0.5"
          />
          <div class="flex-1">
            <h3
              class="text-lg font-semibold text-foreground m-0 mb-1 group-hover:underline underline-offset-4"
            >
              {platform.title}
            </h3>
            <p class="text-sm text-muted-foreground m-0">{platform.desc}</p>
          </div>
          <ArrowRight
            class="size-5 mt-1 text-muted-foreground group-hover:text-foreground transition-colors"
            aria-hidden="true"
          />
        </a>
        <!-- eslint-enable svelte/no-navigation-without-resolve -->
      </li>
    {/each}
  </ul>
  <p class="text-sm text-muted-foreground mt-4 mb-0">
    Guides for GCP, Azure, Heroku, and other cloud platforms are coming soon.
  </p>

  <h2 class="text-2xl font-bold mt-12 mb-4">What the server sends to the project</h2>
  <p class="text-muted-foreground mb-4">
    Once a day, the server sends a small
    <a
      href={resolve("/docs/[...slug]", { slug: "usage-report" })}
      class="text-primary hover:underline"
    >
      usage report
    </a>
    to the Nocturne project. It has no health data and no personal data. You can opt out of usage
    tracking on the Administration page. The version of the server and its number of active sites
    are always sent.
  </p>

  <h2 class="text-2xl font-bold mt-12 mb-4">After the installation</h2>
  <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
    <li>
      <a href={resolve("/docs/installation/lost-env-file")} class="text-primary hover:underline">
        Lost the .env file
      </a>: make new keys and passwords, and set them in your database.
    </li>
    <li>
      <a href={resolve("/docs/installation/move-server")} class="text-primary hover:underline">
        Move to another server
      </a>: move Nocturne to new hardware with all of its data.
    </li>
  </ul>

  <h2 class="text-2xl font-bold mt-12 mb-4">Platform notes</h2>

  <h3 class="text-xl font-semibold mt-6 mb-3">Linux (Ubuntu/Debian)</h3>
  <p class="text-muted-foreground mb-4">
    Install Docker using the official repository for the latest version. Both x86_64 and ARM64
    architectures are supported.
  </p>

  <h3 class="text-xl font-semibold mt-6 mb-3">Raspberry Pi</h3>
  <p class="text-muted-foreground mb-4">
    Nocturne supports ARM64 architecture. Use Raspberry Pi 4 or newer with 64-bit Raspberry Pi OS.
  </p>

  <h3 class="text-xl font-semibold mt-6 mb-3">Windows / macOS</h3>
  <p class="text-muted-foreground mb-4">
    Use Docker Desktop with WSL2 backend (Windows) or the native Docker Desktop (macOS). Both Intel
    and Apple Silicon Macs are supported.
  </p>
</div>
