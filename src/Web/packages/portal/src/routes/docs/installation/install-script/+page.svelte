<script lang="ts">
  import { resolve } from "$app/paths";
  import NextSteps from "#lib/components/docs/NextSteps.svelte";
  import SupportNocturne from "#lib/components/docs/SupportNocturne.svelte";
  import CodeBlock from "#lib/components/docs/CodeBlock.svelte";
  import InstallSteps from "#lib/components/docs/install/InstallSteps.svelte";
  import { guideSteps } from "#lib/components/docs/install/install-guides.svelte.js";
  import { bodies } from "#lib/components/docs/install/install-script/bodies.js";
  import { REPAIR_COMMAND } from "#lib/components/docs/install/install-script/commands.js";
  import { CODE, SUMMARY } from "#lib/components/docs/install/classes.js";
  import InstallGuideBar from "#lib/components/docs/install/InstallGuideBar.svelte";
  import { createInstallGuide } from "#lib/components/docs/install/guide.svelte.js";

  const guide = createInstallGuide({ id: "install-script" });

  // @wc-ignore
  const proxyCommand = $derived(`sudo BASE_DOMAIN=${guide.commandHost} EDGE=proxy bash install.sh`);
  // @wc-ignore
  const updateCommand = "cd /opt/nocturne && sudo docker compose pull && sudo docker compose up -d";
  // @wc-ignore
  const logsCommand = "sudo journalctl -u nocturne\ncd /opt/nocturne && sudo docker compose logs";
</script>

<div class="max-w-3xl">
  <h1 class="text-4xl font-bold tracking-tight mb-4">Install script</h1>
  <p class="text-lg text-muted-foreground mb-8">
    One script installs Nocturne on a Linux server. It installs Docker, makes the keys and
    passwords, gets the HTTPS certificates and starts Nocturne. You do not need to know Docker.
  </p>

  <InstallSteps id="install-script" {bodies} place="above-bar" />

  <InstallGuideBar steps={guideSteps("install-script")} />

  <InstallSteps id="install-script" {bodies} place="below-bar" />

  <h2 data-install-step="next-steps" class="text-2xl font-bold mt-12 mb-4">Next steps</h2>
  <NextSteps />

  <h2 class="text-2xl font-bold mt-12 mb-4">After the installation</h2>
  <details class="mb-3">
    <summary class={SUMMARY}>Update Nocturne</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      Watchtower is included and checks for image updates daily, except for Caddy and Postgres. To
      update everything, including Caddy and Postgres:
    </p>
    <CodeBlock code={updateCommand} class="mb-4" />
    <p class="text-muted-foreground mb-4">
      Watchtower updates images, not the compose file. To get the compose file of the latest
      release, run <code class={CODE}>{REPAIR_COMMAND}</code>.
    </p>
    <p class="text-muted-foreground mb-4">
      If you installed before <code class={CODE}>DATA_PROTECTION_KEY</code> was added, run
      <code class={CODE}>{REPAIR_COMMAND}</code> one time. It adds the key to
      <code class={CODE}>.env</code>. When Nocturne starts, it uses the key to encrypt the keys that
      protect authenticator app secrets, sign-in provider (OIDC) client secrets and the server
      signing key. Data that these keys protect stays readable. Until you run it, Nocturne writes a
      warning to the log, and each platform administrator gets a notification.
    </p>
  </details>
  <details class="mb-3">
    <summary class={SUMMARY}>Files, logs and restarts</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      Everything is in <code class={CODE}>/opt/nocturne</code>. The keys and passwords are in
      <code class={CODE}>.env</code> there. Keep a copy of that file in a location that is not this
      server, and not with your database backups. A person who has a database backup and the
      <code class={CODE}>DATA_PROTECTION_KEY</code> value from that file can read authenticator app
      secrets, sign-in provider (OIDC) client secrets and the server signing key. If you lose the
      value, Nocturne does not start until you set the original value again. As a last resort only,
      you can delete the encrypted keys. That loses every authenticator app setup, the stored client
      secrets of sign-in providers, the identity of this server to other servers, and guest-link
      sessions. Sign-in through a provider with a stored client secret fails until the secret is
      entered again. The steps are in
      <a
        href="{resolve('/docs/installation/docker-compose')}#lose-data-protection-key"
        class="text-primary hover:underline"
      >
        "If you lose DATA_PROTECTION_KEY"
      </a>
      in the Docker Compose guide. Run them in <code class={CODE}>/opt/nocturne</code>, and put
      <code class={CODE}>sudo</code> in front of each <code class={CODE}>docker</code>
      command. Nocturne starts again by itself when the server restarts. To see the logs:
    </p>
    <CodeBlock code={logsCommand} class="mb-4" />
    <p class="text-muted-foreground mb-4">
      The
      <a href={resolve("/docs/installation/docker-compose")} class="text-primary hover:underline">
        Docker Compose guide
      </a>
      has the troubleshooting steps. Run its commands in <code class={CODE}>/opt/nocturne</code>.
    </p>
    <p class="text-muted-foreground mb-4">
      If you lose <code class={CODE}>.env</code>, see
      <a href={resolve("/docs/installation/lost-env-file")} class="text-primary hover:underline">
        Lost the .env file
      </a>. To move Nocturne to new hardware, see
      <a href={resolve("/docs/installation/move-server")} class="text-primary hover:underline">
        Move to another server
      </a>.
    </p>
  </details>
  <details class="mb-3">
    <summary class={SUMMARY}>Use your own reverse proxy</summary>
    <p class="text-muted-foreground mt-2 mb-4">
      If you already operate a reverse proxy, such as nginx, Traefik or Caddy, it can serve HTTPS
      for Nocturne. Add <code class={CODE}>EDGE=proxy</code> to the command in Step 2. The installer
      then does not start its own HTTPS server and does not wait for DNS:
    </p>
    <CodeBlock code={proxyCommand} class="mb-4" />
    <p class="text-muted-foreground mb-4">
      Nocturne answers on port 8080 of the server. To use another port, also add
      <code class={CODE}>PROXY_PORT=</code> with that port. This port does not go through your
      proxy, so it listens only on <code class={CODE}>127.0.0.1</code>, for a proxy on the same
      server. For a proxy on another computer, also add <code class={CODE}>PROXY_BIND=</code> with
      the LAN address of the server. Do not forward this port from the internet.
    </p>
    <p class="text-muted-foreground mb-4">
      Point your proxy at this port of the server.
      <a
        href={resolve("/docs/[...slug]", { slug: "installation/reverse-proxy" })}
        class="text-primary hover:underline"
      >
        Bring your own reverse proxy
      </a>
      has the headers that your proxy must send, and configurations for nginx, Traefik and Caddy.
    </p>
  </details>
  <details class="mb-8">
    <summary class={SUMMARY}>When to use a different guide</summary>
    <ul class="list-disc list-inside space-y-2 text-muted-foreground mt-2 mb-4">
      <li>
        You want the PostgreSQL data in a host directory: use the
        <a href={resolve("/docs/installation/docker-compose")} class="text-primary hover:underline">
          Docker Compose guide
        </a>.
      </li>
      <li>
        You use a Proxmox VE server: the
        <a
          href={resolve("/docs/[...slug]", { slug: "installation/proxmox" })}
          class="text-primary hover:underline"
        >
          Proxmox VE guide
        </a>
        makes a container and runs this same installer in it.
      </li>
      <li>
        You manage your server with Portainer: use the
        <a href={resolve("/docs/installation/portainer")} class="text-primary hover:underline">
          Portainer guide
        </a>.
      </li>
      <li>
        You do not have a server: the
        <a href={resolve("/docs/installation/oracle-cloud")} class="text-primary hover:underline">
          Oracle Cloud guide
        </a>
        makes a free one and runs this same installer on it.
      </li>
    </ul>
  </details>

  <SupportNocturne />
</div>
