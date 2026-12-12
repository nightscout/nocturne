<script lang="ts">
    import { ArtworkHero } from "water-ui";
    import { resolve } from "$app/paths";
    import NextSteps from "#lib/components/docs/NextSteps.svelte";
    import SupportNocturne from "#lib/components/docs/SupportNocturne.svelte";
    import EnvFileGenerator from "#lib/components/docs/EnvFileGenerator.svelte";
    import CodeBlock from "#lib/components/docs/CodeBlock.svelte";
    import InstallGuideBar from "#lib/components/docs/install/InstallGuideBar.svelte";
    import StepHeading from "#lib/components/docs/install/StepHeading.svelte";
    import RouteChoice from "#lib/components/docs/install/RouteChoice.svelte";
    import Domain from "#lib/components/docs/install/Domain.svelte";
    import SiteLink from "#lib/components/docs/install/SiteLink.svelte";
    import KeyFields from "#lib/components/docs/install/KeyFields.svelte";
    import CopyKeysFile from "#lib/components/docs/install/CopyKeysFile.svelte";
    import { createInstallGuide } from "#lib/components/docs/install/guide.svelte.js";
    import { RESET_KEY_RING_SQL } from "#lib/components/docs/install/key-ring-reset.js";
    import { DOCS_HERO } from "#lib/data/docs-artwork.js";
    import envExample from "#lib/release/portainer/default.env.example?raw";
    import stackFile from "#lib/release/portainer/docker-compose.yaml?raw";

    const hero = DOCS_HERO["installation/portainer"];

    const templateUrl = "https://raw.githubusercontent.com/nightscout/nocturne/main/deploy/portainer/templates.json";

    const guide = createInstallGuide({ id: "portainer", envTemplate: envExample });
    const route = $derived(guide.choice("deploy", "template"));

    const STEPS = [
        { id: "keys", title: "Make your keys and passwords" },
        { id: "deploy", title: "Deploy in Portainer" },
        { id: "verify", title: "Open your site" },
    ];

    const ROUTES = [
        {
            value: "template",
            title: "App template",
            description: "Portainer shows a form. You paste one value into each field.",
            recommended: true,
        },
        {
            value: "editor",
            title: "Stack editor",
            description: "You paste the stack file and the keys file into Portainer.",
        },
    ];

    // The labels of the template's form, as Portainer shows them.
    const TEMPLATE_FIELDS = [
        { label: "Base domain", name: "BASE_DOMAIN" },
        { label: "Instance key", name: "INSTANCE_KEY" },
        { label: "Data protection key", name: "DATA_PROTECTION_KEY" },
        { label: "PostgreSQL bootstrap password", name: "POSTGRES_PASSWORD" },
        { label: "Migrator role password", name: "POSTGRES_MIGRATOR_PASSWORD" },
        { label: "App role password", name: "POSTGRES_APP_PASSWORD" },
        { label: "Web role password", name: "POSTGRES_WEB_PASSWORD" },
    ];

    // @wc-ignore
    const resetKeyRingSql = `psql -U nocturne -d nocturne -c '${RESET_KEY_RING_SQL}'`;

    // @wc-ignore
    const POSTGRES_IMAGE = "postgres:17.6";
    // @wc-ignore
    const ARCHIVE_FILE = "nocturne-postgres-data.tar";
    // @wc-ignore
    const findVolumeCommand = "docker volume ls --filter name=nocturne-postgres-data";
    // @wc-ignore
    const archiveCommand = `docker run --rm --user 0 -e HOST_OWNER="$(id -u):$(id -g)" -v "<volume>:/var/lib/postgresql/data:ro" -v "$PWD:/backup" ${POSTGRES_IMAGE} sh -c 'umask 077 && tar --numeric-owner -C /var/lib/postgresql -cpf /backup/${ARCHIVE_FILE} data && chown "$HOST_OWNER" /backup/${ARCHIVE_FILE}'\ntar -tf ${ARCHIVE_FILE} | head`;
    // @wc-ignore
    const copyCommand = `scp ${ARCHIVE_FILE} <user>@<new-server>:`;
    // @wc-ignore
    const createVolumeCommand = "docker volume create <volume>";
    // @wc-ignore
    const emptyCheckCommand = `docker run --rm -v "<volume>:/var/lib/postgresql/data" ${POSTGRES_IMAGE} ls -A /var/lib/postgresql/data`;
    // @wc-ignore
    const restoreCommand = `docker run --rm --user 0 -v "<volume>:/var/lib/postgresql/data" -v "$PWD:/backup" ${POSTGRES_IMAGE} tar --numeric-owner -C /var/lib/postgresql -xpf /backup/${ARCHIVE_FILE}`;
    // @wc-ignore
    const CODE = "text-xs bg-muted/50 px-1.5 py-0.5 rounded";
    // @wc-ignore
    const SUMMARY = "text-sm font-medium text-muted-foreground cursor-pointer hover:text-foreground";
</script>

<div class="max-w-3xl">
    <ArtworkHero
        artwork={hero.artwork}
        palette={hero.palette}
        motion="auto"
        autoplay="once"
        size={400}
        wrap={hero.wrap ?? true}
    />
    <div class="flex items-center gap-4 mb-4">
        <img
            src="/logos/portainer.jpg"
            alt="Portainer"
            class="w-12 h-12 rounded-lg object-cover shrink-0"
        />
        <h1 class="text-4xl font-bold tracking-tight">Portainer</h1>
    </div>
    <p class="text-lg text-muted-foreground mb-8">
        Deploy Nocturne using the Portainer web interface. No command-line access required.
    </p>

    <h2 class="text-2xl font-bold mt-8 mb-4">Before you start</h2>
    <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-8">
        <li>A running Portainer instance (Community or Business Edition)</li>
        <li>Docker Engine 24+ and Docker Compose 2.23.1+</li>
        <li>
            A domain with a DNS <strong>A</strong> record for <Domain /> that points at your
            server. To run more than one tenant, add a wildcard <strong>A</strong> record for
            <Domain prefix="*." /> also.
        </li>
        <li>Ports <strong>80</strong> and <strong>443</strong> open to the internet for automatic TLS certificates.</li>
    </ul>

    <InstallGuideBar steps={STEPS} />

    <StepHeading id="keys">Step 1: Make your keys and passwords</StepHeading>
    <p class="text-muted-foreground mb-4">
        This page made a file in your browser, with a new random value for each key and
        password. The values do not leave your browser. Download the file and keep a copy.
        Step 2 uses these values.
    </p>
    <EnvFileGenerator />

    <StepHeading id="deploy">Step 2: Deploy in Portainer</StepHeading>
    <p class="text-muted-foreground mb-4">
        There are two procedures. Select one. This page then shows only that procedure.
    </p>
    <RouteChoice id="deploy" label="How to deploy in Portainer" options={ROUTES} fallback="template" />

    {#if route === "template"}
        <h3 data-install-step="1" class="text-xl font-semibold mt-6 mb-3">Add the template URL</h3>
        <p class="text-muted-foreground mb-4">
            In Portainer, go to <strong class="text-foreground">Settings &rsaquo; App Templates</strong> and
            set the URL to:
        </p>
        <CodeBlock code={templateUrl} class="mb-4" />
        <p class="text-muted-foreground mb-8">
            Select <strong class="text-foreground">Save settings</strong>.
        </p>

        <h3 data-install-step="2" class="text-xl font-semibold mt-6 mb-3">Deploy from the template</h3>
        <ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
            <li>
                Navigate to <strong class="text-foreground">App Templates</strong> in the sidebar.
            </li>
            <li>
                Find <strong class="text-foreground">Nocturne</strong> in the list and select it.
            </li>
            <li>
                Fill in the configuration form. Copy each value below into the field with the same
                name.
                <KeyFields fields={TEMPLATE_FIELDS} keysStep="keys" />
            </li>
            <li>
                Leave the other fields as they are. If you do not need Discord, Telegram, Slack,
                or WhatsApp, leave their fields blank. You can configure them later.
            </li>
            <li>
                Select <strong class="text-foreground">Deploy the stack</strong>.
            </li>
        </ol>
    {:else}
        <ol data-install-step="manual" class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
            <li>
                In Portainer, go to <strong class="text-foreground">Stacks &rsaquo; Add stack</strong>.
                Name it <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">nocturne</code>
                and select <strong class="text-foreground">Web editor</strong>.
            </li>
            <li>
                Paste the contents of <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">docker-compose.yaml</code>
                into the editor. The file is below. It is also in the
                <a href="https://github.com/nightscout/nocturne/releases/latest" class="text-primary hover:underline">latest GitHub Release</a>.
                <details class="mt-3">
                    <summary class={SUMMARY}>Show docker-compose.yaml</summary>
                    <CodeBlock code={stackFile} class="mt-2" maxHeight="400px" />
                </details>
            </li>
            <li>
                Scroll to <strong class="text-foreground">Environment variables</strong>. Select
                <strong class="text-foreground">Advanced mode</strong>. Paste the file that you
                made in Step 1.
                <div class="mt-3">
                    <CopyKeysFile keysStep="keys" />
                </div>
            </li>
            <li>
                Select <strong class="text-foreground">Deploy the stack</strong>.
            </li>
        </ol>
    {/if}

    <StepHeading id="verify" installStep="verify">Step 3: Open your site</StepHeading>
    <p class="text-muted-foreground mb-4">
        In Portainer, go to your <strong class="text-foreground">nocturne</strong> stack.
        Make sure that all containers show as <strong class="text-foreground">Running</strong>. Select any
        container to view its logs and check for errors.
    </p>
    <p class="text-muted-foreground mb-8">
        Then open <SiteLink />. The bundled Caddy proxy obtains Let's Encrypt TLS certificates
        automatically, with no certificate files to manage. Each tenant subdomain gets its own
        certificate on demand the first time it is visited.
    </p>

    <h2 data-install-step="next-steps" class="text-2xl font-bold mt-12 mb-4">Next steps</h2>
    <NextSteps />

    <h2 class="text-2xl font-bold mt-12 mb-4">After the installation</h2>
    <details class="mb-3">
        <summary class={SUMMARY}>Update Nocturne</summary>
        <p class="text-muted-foreground mt-2 mb-4">
            Watchtower is included and checks for image updates daily, except for Caddy and Postgres. To update everything, including Caddy and Postgres, in Portainer:
        </p>
        <ol class="list-decimal list-inside space-y-2 text-muted-foreground mb-4">
            <li>Navigate to your <strong class="text-foreground">nocturne</strong> stack</li>
            <li>Select <strong class="text-foreground">Editor</strong></li>
            <li>Select <strong class="text-foreground">Update the stack</strong></li>
            <li>Check <strong class="text-foreground">Re-pull image and redeploy</strong></li>
            <li>Select <strong class="text-foreground">Update</strong></li>
        </ol>
    </details>
    <details class="mb-3">
        <summary class={SUMMARY}>Add DATA_PROTECTION_KEY to an existing installation</summary>
        <p class="text-muted-foreground mt-2 mb-4">
            Nocturne encrypts the keys that protect authenticator app secrets, sign-in provider (OIDC) client secrets and its
            server signing key with <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">DATA_PROTECTION_KEY</code>.
            If your stack does not have this variable, these keys are not encrypted in the database.
            Nocturne then writes a warning to the log, and each platform administrator gets a notification.
        </p>
        <ol class="list-decimal list-inside space-y-2 text-muted-foreground mb-4">
            <li>
                Copy the <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">DATA_PROTECTION_KEY</code>
                value from the file in Step 1. Do not change the other variables of your stack.
            </li>
            <li>
                In your <strong class="text-foreground">nocturne</strong> stack, add the variable
                <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">DATA_PROTECTION_KEY</code> with that value.
            </li>
            <li>
                If you used the stack editor, paste the <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">docker-compose.yaml</code>
                of this release into the editor.
            </li>
            <li>Update the stack.</li>
        </ol>
        <p class="text-muted-foreground mb-4">
            When Nocturne starts, it encrypts the stored keys. Data that these keys protect stays
            readable. Keep a copy of the value in a different location from your database backups.
            If you lose it, see "If you lose DATA_PROTECTION_KEY".
        </p>
    </details>
    <details class="mb-3">
        <summary class={SUMMARY}>If you lose DATA_PROTECTION_KEY</summary>
        <p class="text-muted-foreground mt-2 mb-4">
            Nocturne does not start until you set the original value of
            <code class={CODE}>DATA_PROTECTION_KEY</code> again. You cannot recover it from the
            database. If you cannot find the original value, you can delete the encrypted keys as a
            last resort:
        </p>
        <ol class="list-decimal list-inside space-y-2 text-muted-foreground mb-4">
            <li>
                In Portainer, open <strong class="text-foreground">Containers</strong>. Stop the
                container of the <code class={CODE}>nocturne-api</code> service. Do not stop the
                stack: the next step needs the PostgreSQL container.
            </li>
            <li>
                Open the console of the container of the
                <code class={CODE}>nocturne-postgres-server</code> service, and run this command.
                It deletes the encrypted keys and the data that only they can read.
                <code class={CODE}>psql</code> needs a password: type the value of
                <code class={CODE}>POSTGRES_PASSWORD</code> from the variables of your stack. If you
                changed <code class={CODE}>POSTGRES_USERNAME</code>, use that name in place of
                <code class={CODE}>nocturne</code> after <code class={CODE}>-U</code>.
                <CodeBlock code={resetKeyRingSql} class="mt-2" />
            </li>
            <li>
                In your <strong class="text-foreground">nocturne</strong> stack, put a new value in
                <code class={CODE}>DATA_PROTECTION_KEY</code>. Use a value from
                <code class={CODE}>openssl rand -hex 32</code>. Then update the stack. This starts
                the API again.
            </li>
        </ol>
        <p class="text-muted-foreground mb-2">
            Nocturne makes new keys and encrypts them with the new value. This loses:
        </p>
        <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
            <li>
                Authenticator app setups. Each person who used an authenticator app signs in
                without a code until they set it up again. Trusted devices are removed.
            </li>
            <li>
                The client secrets of sign-in providers (OIDC) that Nocturne stores. The providers
                stay on, but sign-in through such a provider fails until its client secret is
                entered again. A platform administrator who can still sign in, for example with a
                passkey, enters each secret again. In Nocturne, go to Settings, Administration,
                Identity providers, and edit each provider. If no platform administrator can sign
                in, use the instance key. The steps are in "Sign in again after a key reset" in the
                <a href="{resolve('/scalar')}#nocturne/tag/guide-operator-usage" class="text-primary hover:underline">operator guide</a>.
                Providers that you set in the configuration are not changed.
            </li>
            <li>
                The identity of this server to other servers that link to it. Nocturne makes a new
                identity, and each of those servers must approve it again.
            </li>
            <li>Guest-link sessions. Each guest needs a new guest link.</li>
        </ul>
        <p class="text-muted-foreground mb-4">
            Your glucose data, treatments and settings stay in the database.
        </p>
    </details>
    <details class="mb-3">
        <summary class={SUMMARY}>Restarts and logs</summary>
        <p class="text-muted-foreground mt-2 mb-4">
            The stack uses the same restart policy and log rotation as the
            <a href={resolve("/docs/installation/docker-compose")} class="text-primary hover:underline">Docker Compose bundle</a>.
            Portainer stacks do not read override files. To keep your own logging driver,
            edit the <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">logging</code>
            section of each service in the stack editor instead.
        </p>
    </details>
    <details class="mb-3">
        <summary class={SUMMARY}>Connectors</summary>
        <p class="text-muted-foreground mt-2 mb-4">
            Data source connectors (Dexcom, LibreLinkUp, Glooko, and others) are configured through the
            Nocturne UI after deployment. No compose changes are required.
        </p>
    </details>
    <details class="mb-3">
        <summary class={SUMMARY}>Move Nocturne to another server</summary>
        <p class="text-muted-foreground mt-2 mb-4">
            Use these steps to move Nocturne to new hardware. You copy the stopped PostgreSQL data
            to the new server and start the same stack there. Schedule downtime first. Nocturne is
            off from the time you stop the old server until the new server runs.
        </p>
        <p class="text-muted-foreground mb-4">
            This copies PostgreSQL's physical data directory. The new server must use the same
            PostgreSQL major version and the same processor type, for example both x86_64 or both
            ARM64. PostgreSQL does not support a copy of its files between processor types.
            A Portainer stack keeps its database in a named Docker volume. It keeps its
            environment values in the stack, not in a file on disk. These commands assume that
            Docker runs on a Linux host and that you can open a shell on it.
        </p>
        <p class="text-muted-foreground mb-2">
            <strong class="text-foreground">Keep the same domain.</strong> Do not change
            <code class={CODE}>BASE_DOMAIN</code>. Nocturne uses the domain in many places. For
            example:
        </p>
        <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
            <li>
                <strong class="text-foreground">Passkeys.</strong> The relying party ID of a passkey
                is the host name in <code class={CODE}>BASE_DOMAIN</code>. A passkey works only on
                that domain and its subdomains. A passkey from the old domain does not work on a new
                domain.
            </li>
            <li>
                <strong class="text-foreground">Sign-in providers.</strong> The callback URL of each
                OpenID Connect provider is
                <Domain prefix="https://" suffix="/api/auth/oidc/callback" />.
                On a new domain, register the new URL with each provider.
            </li>
            <li>
                <strong class="text-foreground">Share links.</strong> A public share link has the
                form <Domain prefix="https://<token>.share." />. A link that you sent still names the
                old domain.
            </li>
            <li>
                <strong class="text-foreground">Tenants.</strong> Nocturne finds a tenant from the
                first label of the host name. A tenant answers at
                <Domain prefix="<slug>." />.
            </li>
        </ul>
        <ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-4">
            <li>
                On the old server, update Nocturne to the latest release, as in "Update Nocturne"
                above. Check that Nocturne works. Then both servers use the same images.
            </li>
            <li>
                In Portainer on the old server, go to your <strong class="text-foreground">nocturne</strong>
                stack and select <strong class="text-foreground">Editor</strong>. Copy the
                <strong class="text-foreground">Environment variables</strong> to a file and keep it
                safe. They include <code class={CODE}>INSTANCE_KEY</code> and the database passwords.
                The database does not hold them. For what you lose without them, see "If you lose
                the .env file" in the
                <a href={resolve("/docs/installation/docker-compose")} class="text-primary hover:underline">Docker Compose guide</a>.
                Also note the name of the stack. If you edited the stack file, copy it too.
            </li>
            <li>
                On the new server, install Docker and Portainer. Do this before the downtime.
            </li>
            <li>
                In Portainer on the old server, go to the stack. In the
                <strong class="text-foreground">Stack details</strong> section, stop the stack. Do
                not delete or remove the stack, and do not delete its volumes. Then, in a shell on
                the old server, find the volume of PostgreSQL. Its name is the name of the stack, an
                underscore, and <code class={CODE}>nocturne-postgres-data</code>.
                <CodeBlock code={findVolumeCommand} class="mt-3" />
            </li>
            <li>
                On the old server, make an archive of the stopped PostgreSQL data, and list its first
                files. Replace <code class={CODE}>&lt;volume&gt;</code> with the name that you found.
                The archive holds your whole database, so only you can read it. The command keeps
                the numeric owner of each file.
                <CodeBlock code={archiveCommand} class="mt-3" />
                Look at the PostgreSQL image tag in the stack file on both servers. The two tags
                must be the same.
            </li>
            <li>
                Copy <code class={CODE}>{ARCHIVE_FILE}</code> to the new server. Use an encrypted
                channel, for example <code class={CODE}>scp</code>. Replace the values in angle
                brackets.
                <CodeBlock code={copyCommand} class="mt-3" />
            </li>
            <li>
                At your DNS provider, change each record that points at the old server to the
                address of the new server. Do this before you start the stack. Change the
                <strong>A</strong> record for <Domain />. If you have a wildcard record for
                <Domain prefix="*." />, change it also. The bundled proxy uses the HTTP-01 challenge
                to get its certificates, so the records must point at the new server on the first
                start. The old certificates stay on the old server.
            </li>
            <li>
                On the new server, create the volume. You will create the stack in the last step.
                The volume name is the name of that stack, an underscore, and
                <code class={CODE}>nocturne-postgres-data</code>. Portainer cannot create a stack
                without deploying it. So you make the volume first. The stack then uses it.
                <CodeBlock code={createVolumeCommand} class="mt-3" />
            </li>
            <li>
                On the new server, check that the volume is empty. The command must show nothing.
                <CodeBlock code={emptyCheckCommand} class="mt-3" />
                If it shows files, stop. Make sure that this is the new server, and that its
                database holds no data that you need. Then delete the stack that uses the volume in
                Portainer, run <code class={CODE}>docker volume rm &lt;volume&gt;</code>, and do the
                create step again.
            </li>
            <li>
                Restore the archive into the empty volume. Run the command in the directory that
                holds <code class={CODE}>{ARCHIVE_FILE}</code>:
                <CodeBlock code={restoreCommand} class="mt-3" />
            </li>
            <li>
                In Portainer on the new server, create the stack with the same name. Use the same
                stack file and the environment values that you copied from the old stack, as in "Deploy in
                Portainer". Do not make new keys or passwords. Select
                <strong class="text-foreground">Deploy the stack</strong>. Then do Step 3 to verify
                the installation, and check your existing Nocturne data.
            </li>
        </ol>
        <p class="text-muted-foreground">
            Keep the old server and its volume until the new server is verified. Do not start the
            old stack again after the new server takes new data. Then the two databases are
            different, and you cannot merge them. When the new server is verified, delete
            <code class={CODE}>{ARCHIVE_FILE}</code> on both servers. It holds your whole database.
        </p>
    </details>
    <details class="mb-8">
        <summary class={SUMMARY}>PostgreSQL host-directory storage</summary>
        <p class="text-muted-foreground mt-2 mb-4">
            Portainer's stack editor and app template use the default named Docker volume.
            Portainer does not apply Compose override files. To put PostgreSQL data in a host
            directory, deploy the Docker Compose bundle from the command line with both
            <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">docker-compose.yaml</code>
            and <code class="text-xs bg-muted/50 px-1 py-0.5 rounded">docker-compose.bind-data.yaml</code>.
            See the <a href={resolve("/docs/installation/docker-compose")} class="text-primary hover:underline">Docker Compose guide</a>
            for setup and existing-database migration precautions.
        </p>
    </details>

    <SupportNocturne />
</div>
