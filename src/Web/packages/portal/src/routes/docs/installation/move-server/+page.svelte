<script lang="ts">
    import { ArtworkHero } from "water-ui";
    import { resolve } from "$app/paths";
    import { DOCS_HERO } from "#lib/data/docs-artwork.js";
    import Callout from "@nocturne/cms/components/Callout.svelte";
    import CodeBlock from "#lib/components/docs/CodeBlock.svelte";
    import SupportNocturne from "#lib/components/docs/SupportNocturne.svelte";
    import InstallGuideBar from "#lib/components/docs/install/InstallGuideBar.svelte";
    import StepHeading from "#lib/components/docs/install/StepHeading.svelte";
    import RouteChoice from "#lib/components/docs/install/RouteChoice.svelte";
    import Domain from "#lib/components/docs/install/Domain.svelte";
    import SiteLink from "#lib/components/docs/install/SiteLink.svelte";
    import ApiCheck from "#lib/components/docs/site/ApiCheck.svelte";
    import { createInstallGuide } from "#lib/components/docs/install/guide.svelte.js";

    const hero = DOCS_HERO["installation/move-server"];

    const guide = createInstallGuide({ id: "move-server" });
    const install = $derived(guide.choice("install", "install-script"));
    const installScript = $derived(install === "install-script");
    const portainer = $derived(install === "portainer");
    // The install script always uses a Docker volume. Only a hand install can use a host directory.
    const hostData = $derived(install === "docker-compose" && guide.choice("storage", "volume") === "host");
    const ownProxy = $derived(install === "docker-compose" && guide.choice("proxy", "bundled") === "own");

    const STEPS = [
        { id: "prepare", title: "Prepare both servers" },
        { id: "archive", title: "Stop and archive the old server" },
        { id: "copy", title: "Copy the files to the new server" },
        { id: "dns", title: "Point your domain at the new server" },
        { id: "restore", title: "Restore the database" },
        { id: "start", title: "Start and check the new server" },
    ];

    const INSTALL_ROUTES = [
        {
            value: "install-script",
            title: "The install script",
            description: "Nocturne is in /opt/nocturne on the server.",
        },
        {
            value: "docker-compose",
            title: "Docker Compose by hand",
            description: "You downloaded the release bundle to a folder and started it yourself.",
        },
        {
            value: "portainer",
            title: "Portainer",
            description: "You deployed a stack in Portainer.",
        },
    ];

    const PROXY_ROUTES = [
        {
            value: "bundled",
            title: "The bundled proxy",
            description: "Caddy gets and renews the TLS certificates.",
        },
        {
            value: "own",
            title: "My own reverse proxy",
            description: "nginx, Traefik, or a different proxy that you operate.",
        },
    ];

    const STORAGE_ROUTES = [
        {
            value: "volume",
            title: "A Docker volume",
            description: "Docker manages the storage.",
        },
        {
            value: "host",
            title: "A host directory",
            description: "PostgreSQL keeps its data in a directory that you selected.",
        },
    ];

    // File names and commands, not user-facing text.
    // @wc-ignore
    const POSTGRES_IMAGE = "postgres:17.6";
    // @wc-ignore
    const ARCHIVE_FILE = "nocturne-postgres-data.tar";
    // @wc-ignore
    const RELEASE = "https://github.com/nightscout/nocturne/releases/latest/download/";
    // @wc-ignore
    const BASE_FILE = "docker-compose.yaml";
    // @wc-ignore
    const BIND_FILE = "docker-compose.bind-data.yaml";
    // @wc-ignore
    const PROXY_FILE = "docker-compose.byo-proxy.yaml";

    // The install script keeps its Compose files in COMPOSE_FILE in .env, so a bare command runs them.
    const files = $derived([BASE_FILE, ...(hostData ? [BIND_FILE] : []), ...(ownProxy ? [PROXY_FILE] : [])]);
    // @wc-ignore
    const compose = $derived(
        installScript
            ? "sudo docker compose"
            : files.length === 1
              ? "docker compose"
              : `docker compose ${files.map((file) => `-f ${file}`).join(" ")}`,
    );
    const docker = $derived(installScript ? "sudo docker" : "docker");
    // @wc-ignore
    const folder = $derived(installScript ? "/opt/nocturne" : "nocturne");

    // The installer's COMPOSE_FILE names the proxy override when it was run with EDGE=proxy.
    // @wc-ignore
    const downloadCommand = $derived(
        installScript
            ? `sudo mkdir -p /opt/nocturne && cd /opt/nocturne\n${[BASE_FILE, PROXY_FILE].map((file) => `sudo curl -LO ${RELEASE}${file}`).join("\n")}`
            : ["mkdir nocturne && cd nocturne", ...files.map((file) => `curl -LO ${RELEASE}${file}`)].join("\n"),
    );
    // @wc-ignore
    const disableCommand = "sudo systemctl disable nocturne";
    const findPostgres = (command: string) =>
        `postgres_container="$(${command} ps -aq nocturne-postgres-server)"\ntest -n "$postgres_container"`;
    // @wc-ignore
    const stopCommand = $derived(`cd ${folder}\n${compose} stop\n${findPostgres(compose)}`);
    // @wc-ignore
    const archiveCommand = $derived(
        `${docker} run --rm --user 0 -e HOST_OWNER="$(id -u):$(id -g)" --volumes-from "$postgres_container" -v "$PWD:/backup" ${POSTGRES_IMAGE} sh -c 'umask 077 && tar --numeric-owner -C /var/lib/postgresql -cpf /backup/${ARCHIVE_FILE} data && chown "$HOST_OWNER" /backup/${ARCHIVE_FILE}'\ntar -tf ${ARCHIVE_FILE} | head`,
    );
    // @wc-ignore
    const imageCommand = $derived(`grep library/postgres ${BASE_FILE}`);
    // @wc-ignore
    const readableEnvCommand = 'sudo install -m 600 -o "$(id -un)" .env ~/nocturne.env';
    // @wc-ignore
    const copyCommand = $derived(
        installScript
            ? `scp ${ARCHIVE_FILE} ~/nocturne.env <user>@<new-server>:~/`
            : `scp ${ARCHIVE_FILE} .env <user>@<new-server>:<nocturne-folder>/`,
    );
    // @wc-ignore
    const placeCommand = `cd /opt/nocturne\nsudo mv ~/${ARCHIVE_FILE} .\nsudo install -m 600 -o root -g root ~/nocturne.env .env\nrm ~/nocturne.env`;
    // @wc-ignore
    const createCommand = $derived(`${compose} create nocturne-postgres-server\n${findPostgres(compose)}`);
    // @wc-ignore
    const emptyCheckCommand = $derived(
        `${docker} run --rm --volumes-from "$postgres_container" ${POSTGRES_IMAGE} ls -A /var/lib/postgresql/data`,
    );
    // @wc-ignore
    const restoreCommand = $derived(
        `${docker} run --rm --user 0 --volumes-from "$postgres_container" -v "$PWD:/backup" ${POSTGRES_IMAGE} tar --numeric-owner -C /var/lib/postgresql -xpf /backup/${ARCHIVE_FILE}`,
    );
    // The installer adds its systemd unit and its settings, keeps the values in .env and the
    // restored database, and starts Nocturne.
    // @wc-ignore
    const startCommand = $derived(
        installScript
            ? `curl -fsSL ${RELEASE}install.sh -o install.sh\nsudo BASE_DOMAIN=${guide.host ?? "nocturne.example.com"} bash install.sh`
            : `${compose} up -d`,
    );
    // @wc-ignore
    const removeArchiveCommand = $derived(installScript ? `sudo rm ${ARCHIVE_FILE}` : `rm ${ARCHIVE_FILE}`);

    // Portainer.
    // @wc-ignore
    const findVolumeCommand = "docker volume ls --filter name=nocturne-postgres-data";
    // @wc-ignore
    const portainerArchiveCommand = `docker run --rm --user 0 -e HOST_OWNER="$(id -u):$(id -g)" -v "<volume>:/var/lib/postgresql/data:ro" -v "$PWD:/backup" ${POSTGRES_IMAGE} sh -c 'umask 077 && tar --numeric-owner -C /var/lib/postgresql -cpf /backup/${ARCHIVE_FILE} data && chown "$HOST_OWNER" /backup/${ARCHIVE_FILE}'\ntar -tf ${ARCHIVE_FILE} | head`;
    // @wc-ignore
    const portainerCopyCommand = `scp ${ARCHIVE_FILE} <user>@<new-server>:`;
    // @wc-ignore
    const createVolumeCommand = "docker volume create <volume>";
    // @wc-ignore
    const portainerEmptyCheckCommand = `docker run --rm -v "<volume>:/var/lib/postgresql/data" ${POSTGRES_IMAGE} ls -A /var/lib/postgresql/data`;
    // @wc-ignore
    const portainerRestoreCommand = `docker run --rm --user 0 -v "<volume>:/var/lib/postgresql/data" -v "$PWD:/backup" ${POSTGRES_IMAGE} tar --numeric-owner -C /var/lib/postgresql -xpf /backup/${ARCHIVE_FILE}`;

    // @wc-ignore
    const CODE = "text-xs bg-muted/50 px-1.5 py-0.5 rounded";
    // @wc-ignore
    const SUMMARY = "text-sm font-medium text-muted-foreground cursor-pointer hover:text-foreground";
</script>

<div class="max-w-3xl">
    {#if hero}
        <ArtworkHero
            artwork={hero.artwork}
            palette={hero.palette}
            motion="auto"
            autoplay="once"
            size={400}
            wrap={hero.wrap ?? true}
        />
    {/if}
    <h1 class="text-4xl font-bold tracking-tight mb-4">Move to another server</h1>
    <p class="text-lg text-muted-foreground mb-8">
        Move Nocturne to new hardware with all of its data. You copy the stopped PostgreSQL data to
        the new server and start the same stack there.
    </p>

    <h2 class="text-2xl font-bold mt-8 mb-4">Before you start</h2>
    <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
        <li>
            Schedule downtime. Nocturne is off from the time you stop the old server until the new
            server runs.
        </li>
        <li>
            The new server must use the same processor type as the old server, for example both
            x86_64 or both ARM64. PostgreSQL does not support a copy of its files between processor
            types. Both servers use the same PostgreSQL version, because you update the old server
            first.
        </li>
        <li>You need a shell on both servers, and a way to copy files between them, such as <code class={CODE}>scp</code>.</li>
    </ul>
    <Callout type="warning" title="Keep the same domain">
        <p>
            Do not change <code class={CODE}>BASE_DOMAIN</code>. Nocturne uses the domain in many
            places, and a new domain breaks them:
        </p>
        <ul class="list-disc space-y-1 pl-5">
            <li>
                <strong>Passkeys.</strong> A passkey works only on the domain where you made it and
                its subdomains.
            </li>
            <li>
                <strong>Sign-in providers.</strong> Each OpenID Connect provider has the callback URL
                <Domain prefix="https://" suffix="/api/auth/oidc/callback" />.
            </li>
            <li>
                <strong>Share links.</strong> A share link that you sent names the domain, as in
                <Domain prefix="https://<token>.share." />.
            </li>
            <li>
                <strong>Sites.</strong> Each site answers at its own subdomain, as in
                <Domain prefix="<slug>." />.
            </li>
        </ul>
    </Callout>

    <h2 class="text-2xl font-bold mt-8 mb-4">Your setup</h2>
    <p class="text-muted-foreground mb-6">
        Select the answers for your old server. This page then shows only the steps for your answers.
    </p>
    <h3 class="text-base font-semibold mt-4 mb-3">How did you install Nocturne?</h3>
    <RouteChoice id="install" label="How did you install Nocturne?" options={INSTALL_ROUTES} fallback="install-script" />
    {#if install === "docker-compose"}
        <h3 class="text-base font-semibold mt-4 mb-3">What serves HTTPS?</h3>
        <RouteChoice id="proxy" label="What serves HTTPS?" options={PROXY_ROUTES} fallback="bundled" />
        <h3 class="text-base font-semibold mt-4 mb-3">Where does PostgreSQL keep its data?</h3>
        <RouteChoice id="storage" label="Where does PostgreSQL keep its data?" options={STORAGE_ROUTES} fallback="volume" />
    {/if}

    <InstallGuideBar steps={STEPS} />

    <StepHeading id="prepare">Step 1: Prepare both servers</StepHeading>
    <p class="text-muted-foreground mb-4">Do this before the downtime.</p>
    <ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
        <li>
            On the old server, update Nocturne to the latest release, as in "Update Nocturne" in the
            {#if installScript}
                <a href={resolve("/docs/installation/install-script")} class="text-primary hover:underline">install script guide</a>.
            {:else if portainer}
                <a href={resolve("/docs/installation/portainer")} class="text-primary hover:underline">Portainer guide</a>.
            {:else}
                <a href={resolve("/docs/installation/docker-compose")} class="text-primary hover:underline">Docker Compose guide</a>.
            {/if}
            Check that Nocturne works. Then both servers use the same images.
        </li>
        {#if portainer}
            <li>
                In Portainer on the old server, go to your <strong class="text-foreground">nocturne</strong>
                stack and select <strong class="text-foreground">Editor</strong>. Copy the
                <strong class="text-foreground">Environment variables</strong> to a file and keep it
                safe. They include <code class={CODE}>INSTANCE_KEY</code> and the database passwords.
                The database does not hold them. Also note the name of the stack. If you edited the
                stack file, copy it too.
            </li>
            <li>On the new server, install Docker and Portainer.</li>
        {:else}
            <li>
                On the new server, install Docker. Then download the release bundle:
                <CodeBlock code={downloadCommand} class="mt-3" />
                Do not make a new <code class={CODE}>.env</code> file. A new file holds passwords
                that the restored database does not accept. You copy the old file in Step 3.
            </li>
            {#if installScript}
                <li>
                    On the old server, stop the installer from starting Nocturne when the server
                    restarts:
                    <CodeBlock code={disableCommand} class="mt-3" />
                </li>
            {/if}
        {/if}
    </ol>

    <StepHeading id="archive">Step 2: Stop and archive the old server</StepHeading>
    {#if portainer}
        <ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
            <li>
                In Portainer on the old server, go to the stack. In the
                <strong class="text-foreground">Stack details</strong> section, stop the stack. Do not
                delete or remove the stack, and do not delete its volumes.
            </li>
            <li>
                In a shell on the old server, find the volume of PostgreSQL. Its name is the name of
                the stack, an underscore, and <code class={CODE}>nocturne-postgres-data</code>.
                <CodeBlock code={findVolumeCommand} class="mt-3" />
            </li>
            <li>
                Make an archive of the stopped PostgreSQL data, and list its first files. Replace
                <code class={CODE}>&lt;volume&gt;</code> with the name that you found. The archive
                holds your whole database, so only you can read it.
                <CodeBlock code={portainerArchiveCommand} class="mt-3" />
            </li>
        </ol>
    {:else}
        <ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
            <li>
                On the old server, stop the stack without removing its containers or volumes. Then
                record the stopped PostgreSQL container. Do not use <code class={CODE}>down -v</code>.
                It deletes the volumes.
                <CodeBlock code={stopCommand} class="mt-3" />
            </li>
            <li>
                Make an archive of the stopped PostgreSQL data, and list its first files. The archive
                holds your whole database, so only you can read it. The command keeps the numeric
                owner of each file.
                {#if hostData}
                    The PostgreSQL container has your host directory mounted, so the command archives
                    that directory.
                {/if}
                <CodeBlock code={archiveCommand} class="mt-3" />
            </li>
            <li>
                Look at the PostgreSQL image tag in <code class={CODE}>{BASE_FILE}</code> on both
                servers. The two tags must be the same. An update replaces images, not
                <code class={CODE}>{BASE_FILE}</code>, so an older installation can name another tag.
                <CodeBlock code={imageCommand} class="mt-3" />
            </li>
        </ol>
    {/if}

    <StepHeading id="copy">Step 3: Copy the files to the new server</StepHeading>
    <p class="text-muted-foreground mb-4">
        Use an encrypted channel, for example <code class={CODE}>scp</code>. Replace the values in
        angle brackets.
    </p>
    {#if portainer}
        <CodeBlock code={portainerCopyCommand} class="mb-8" />
    {:else}
        {#if installScript}
            <p class="text-muted-foreground mb-4">
                The installer made <code class={CODE}>.env</code> as root. First make a copy that you
                can read:
            </p>
            <CodeBlock code={readableEnvCommand} class="mb-4" />
        {/if}
        <CodeBlock code={copyCommand} class="mb-4" />
        <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
            <li><code class={CODE}>{ARCHIVE_FILE}</code>, your whole database.</li>
            <li>
                <code class={CODE}>.env</code>. It holds <code class={CODE}>INSTANCE_KEY</code> and the
                database passwords. The database does not hold them. If you lost it, see
                <a href={resolve("/docs/installation/lost-env-file")} class="text-primary hover:underline">Lost the .env file</a>.
            </li>
            {#if !installScript}
                <li>
                    Any override files that you made, such as
                    <code class={CODE}>docker-compose.override.yaml</code>. Add them to the command.
                </li>
                <li>
                    <code class={CODE}>{BASE_FILE}</code>, only if the image tags are not the same.
                </li>
            {/if}
        </ul>
        {#if installScript}
            <p class="text-muted-foreground mb-4">On the new server, put the files in place:</p>
            <CodeBlock code={placeCommand} class="mb-4" />
            <p class="text-muted-foreground mb-8">Then remove <code class={CODE}>~/nocturne.env</code> on the old server.</p>
        {:else}
            <div class="mb-8"></div>
        {/if}
    {/if}

    <StepHeading id="dns">Step 4: Point your domain at the new server</StepHeading>
    <p class="text-muted-foreground mb-8">
        At your DNS provider, change each record that points at the old server to the address of the
        new server. Do this before you start the stack.
        {#if ownProxy}
            Your own reverse proxy serves the domain. Point it at port 8080 of the new server, or move
            it to the new server and change the records to that server.
        {:else}
            Change the <strong>A</strong> record for <Domain />. If you have a wildcard record for
            <Domain prefix="*." />, change it also. The bundled proxy uses the HTTP-01 challenge to get
            its certificates, so the records must point at the new server on the first start. The old
            certificates stay on the old server.
            {#if installScript}
                For a domain under duckdns.org, do nothing here. The installer changes the record in
                Step 6 when you give it your DuckDNS token.
            {/if}
        {/if}
    </p>

    <StepHeading id="restore">Step 5: Restore the database</StepHeading>
    {#if portainer}
        <ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
            <li>
                On the new server, create the volume. You create the stack in Step 6, with the same
                name as on the old server. The volume name is the name of that stack, an underscore,
                and <code class={CODE}>nocturne-postgres-data</code>. Portainer starts a stack when it
                creates it. Thus you make the volume first, and the stack then uses it.
                <CodeBlock code={createVolumeCommand} class="mt-3" />
            </li>
            <li>
                Check that the volume is empty. The command must show nothing.
                <CodeBlock code={portainerEmptyCheckCommand} class="mt-3" />
                If it shows files, stop. Make sure that this is the new server, and that its database
                holds no data that you need. Then delete the stack that uses the volume in Portainer,
                run <code class={CODE}>docker volume rm &lt;volume&gt;</code>, and create the volume
                again.
            </li>
            <li>
                Restore the archive into the empty volume. Run the command in the directory that holds
                <code class={CODE}>{ARCHIVE_FILE}</code>:
                <CodeBlock code={portainerRestoreCommand} class="mt-3" />
            </li>
        </ol>
    {:else}
        <ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
            {#if hostData}
                <li>
                    On the new server, create an empty PostgreSQL data directory, as in "Set the
                    PostgreSQL data directory" in the
                    <a href={resolve("/docs/installation/docker-compose")} class="text-primary hover:underline">Docker Compose guide</a>.
                    If its path is not the same as on the old server, change
                    <code class={CODE}>POSTGRES_DATA_PATH</code> in <code class={CODE}>.env</code>.
                </li>
            {/if}
            <li>
                In the <code class={CODE}>{folder}</code> folder on the new server, create the
                PostgreSQL container without starting it:
                <CodeBlock code={createCommand} class="mt-3" />
            </li>
            <li>
                Check that the PostgreSQL data location is empty. The command must show nothing.
                <CodeBlock code={emptyCheckCommand} class="mt-3" />
                {#if hostData}
                    If it shows files, stop. Make sure that this is the new server. Then run
                    <code class={CODE}>{compose} down</code>, make a new empty directory, set
                    <code class={CODE}>POSTGRES_DATA_PATH</code> to it, and do the create step again.
                {:else}
                    If it shows files, stop. Make sure that this is the new server, and that its
                    database holds no data that you need. Then run
                    <code class={CODE}>{compose} down -v</code> and do the create step again.
                {/if}
            </li>
            <li>
                Restore the archive into the empty
                {#if hostData}PostgreSQL data directory{:else}PostgreSQL volume{/if}:
                <CodeBlock code={restoreCommand} class="mt-3" />
            </li>
        </ol>
    {/if}

    <StepHeading id="start">Step 6: Start and check the new server</StepHeading>
    {#if portainer}
        <p class="text-muted-foreground mb-6">
            In Portainer on the new server, create the stack with the same name. Use the same stack
            file and the environment values that you copied from the old stack, as in "Deploy in
            Portainer" in the
            <a href={resolve("/docs/installation/portainer")} class="text-primary hover:underline">Portainer guide</a>.
            Do not make new keys or passwords. Select
            <strong class="text-foreground">Deploy the stack</strong>.
        </p>
    {:else}
        <p class="text-muted-foreground mb-4">
            {#if installScript}
                Run the installer on the new server. It finds the <code class={CODE}>.env</code> file
                and the restored database, keeps their keys and passwords, and starts Nocturne. It also
                starts Nocturne again when the server restarts. If you ran the installer on the old
                server with <code class={CODE}>EDGE=proxy</code> or <code class={CODE}>PROXY_BIND</code>,
                add the same values to the command.
            {:else}
                Start the stack:
            {/if}
        </p>
        <CodeBlock code={startCommand} class="mb-6" />
    {/if}
    <p class="text-muted-foreground mb-4">Then test your site, and sign in to <SiteLink /> to check your data:</p>
    <div class="mb-8">
        <ApiCheck />
    </div>

    <h2 class="text-2xl font-bold mt-12 mb-4">After the move</h2>
    <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
        <li>
            Keep the old server and its volume until the new server is verified. Do not start the old
            stack again after the new server takes new data. Then the two databases are different, and
            you cannot merge them.
        </li>
        <li>
            When the new server is verified, delete <code class={CODE}>{ARCHIVE_FILE}</code> on both
            servers. It holds your whole database.
            {#if !portainer}
                <CodeBlock code={removeArchiveCommand} class="mt-3" />
            {/if}
        </li>
    </ul>
    <details class="mb-8">
        <summary class={SUMMARY}>Why the processor type and the PostgreSQL version must match</summary>
        <p class="text-muted-foreground mt-2">
            This procedure copies the physical data directory of PostgreSQL. PostgreSQL can read only
            files that the same major version wrote, on the same processor type. To move between
            processor types, export the database with <code class={CODE}>pg_dump</code> and import it
            on the new server.
        </p>
    </details>

    <SupportNocturne />
</div>
