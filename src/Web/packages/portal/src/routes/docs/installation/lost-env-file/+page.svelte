<script lang="ts">
    import { resolve } from "$app/paths";
    import Callout from "@nocturne/cms/components/Callout.svelte";
    import CodeBlock from "#lib/components/docs/CodeBlock.svelte";
    import EnvFileGenerator from "#lib/components/docs/EnvFileGenerator.svelte";
    import SupportNocturne from "#lib/components/docs/SupportNocturne.svelte";
    import InstallGuideBar from "#lib/components/docs/install/InstallGuideBar.svelte";
    import StepHeading from "#lib/components/docs/install/StepHeading.svelte";
    import RouteChoice from "#lib/components/docs/install/RouteChoice.svelte";
    import CopyKeysFile from "#lib/components/docs/install/CopyKeysFile.svelte";
    import SiteLink from "#lib/components/docs/install/SiteLink.svelte";
    import ApiCheck from "#lib/components/docs/site/ApiCheck.svelte";
    import { createInstallGuide } from "#lib/components/docs/install/guide.svelte.js";
    import { RESET_KEY_RING_SQL } from "#lib/components/docs/install/key-ring-reset.js";
    import envExample from "#lib/release/docker-compose/default.env.example?raw";


    const guide = createInstallGuide({ id: "lost-env-file", envTemplate: envExample });
    const installScript = $derived(guide.choice("install", "install-script") === "install-script");

    const STEPS = [
        { id: "keys", title: "Make new keys and passwords" },
        { id: "file", title: "Put the file on your server" },
        { id: "passwords", title: "Set the passwords in the database" },
        { id: "start", title: "Start Nocturne" },
        { id: "secrets", title: "Enter your secrets again" },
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
    ];

    // Commands, not user-facing text.
    // @wc-ignore
    const compose = $derived(installScript ? "sudo docker compose" : "docker compose");
    // @wc-ignore
    const folderCommand = $derived(installScript ? "cd /opt/nocturne" : "cd nocturne");
    // @wc-ignore
    const editCommand = $derived(
        installScript
            ? "sudo nano .env    # paste the file, then save it\nsudo chmod 600 .env"
            : "nano .env    # paste the file, then save it",
    );
    // @wc-ignore
    const postgresUpCommand = $derived(`${compose} up -d nocturne-postgres-server`);
    // @wc-ignore
    const allowLocalLogin = $derived(
        [
            `${compose} exec nocturne-postgres-server sh -c 'sed -i "1i local all all trust" "$PGDATA/pg_hba.conf"'`,
            `${compose} kill -s SIGHUP nocturne-postgres-server`,
        ].join("\n"),
    );
    // The page made the passwords, so the command holds them once the reader has saved the file.
    const password = (name: string) => (guide.keysReady ? guide.values?.[name] : undefined) ?? `<${name}>`;
    // @wc-ignore
    const resetPasswords = $derived(
        [
            `${compose} exec nocturne-postgres-server psql -U nocturne -d nocturne \\`,
            `  -c "ALTER ROLE nocturne PASSWORD '${password("POSTGRES_PASSWORD")}'" \\`,
            `  -c "ALTER ROLE nocturne_migrator PASSWORD '${password("POSTGRES_MIGRATOR_PASSWORD")}'" \\`,
            `  -c "ALTER ROLE nocturne_app PASSWORD '${password("POSTGRES_APP_PASSWORD")}'" \\`,
            `  -c "ALTER ROLE nocturne_web PASSWORD '${password("POSTGRES_WEB_PASSWORD")}'"`,
        ].join("\n"),
    );
    // @wc-ignore
    const resetKeyRingCommand = $derived(
        `${compose} exec nocturne-postgres-server psql -U nocturne -d nocturne -c '${RESET_KEY_RING_SQL}'`,
    );
    // @wc-ignore
    const removeLocalLogin = $derived(
        [
            `${compose} exec nocturne-postgres-server sh -c 'sed -i "1d" "$PGDATA/pg_hba.conf"'`,
            `${compose} kill -s SIGHUP nocturne-postgres-server`,
        ].join("\n"),
    );
    // The installer fills in what the release bundle's file lacks (the Compose files, the proxy
    // address) and keeps every value that is set.
    // @wc-ignore
    const startCommand = $derived(installScript ? "sudo /usr/local/sbin/nocturne-up" : `${compose} up -d`);

    // @wc-ignore
    const CODE = "text-xs bg-muted/50 px-1.5 py-0.5 rounded";
</script>

<div class="max-w-3xl">
    <h1 class="text-4xl font-bold tracking-tight mb-4">Lost the .env file</h1>
    <p class="text-lg text-muted-foreground mb-8">
        The <code class={CODE}>.env</code> file holds the instance key, the data protection key and the database passwords
        of your server. The database does not hold them, so a database backup cannot give them
        back. This guide makes new values and sets them in your database.
    </p>

    <Callout type="info" title="Portainer keeps these values in the stack">
        <p>
            If you installed with Portainer, you did not lose them. In Portainer, open your
            <strong>nocturne</strong> stack and select <strong>Editor</strong>. The values are under
            <strong>Environment variables</strong>.
        </p>
    </Callout>

    <h2 class="text-2xl font-bold mt-8 mb-4">Before you start</h2>
    <p class="text-muted-foreground mb-2">
        You cannot recover <code class={CODE}>INSTANCE_KEY</code>. With a new key:
    </p>
    <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
        <li>Alerts stop at Discord, webhooks and the other channels that use a secret, until you enter each secret again.</li>
        <li>Connectors stop until you enter their passwords again.</li>
        <li>Existing share links still work, but Nocturne cannot show them again. To see a link, make a new one.</li>
        <li>Everyone must sign in again.</li>
    </ul>
    <p class="text-muted-foreground mb-2">
        You cannot recover <code class={CODE}>DATA_PROTECTION_KEY</code>. Nocturne does not start
        with a new value until you delete the keys that the old value encrypted. This guide does
        that. This loses:
    </p>
    <ul class="list-disc list-inside space-y-2 text-muted-foreground mb-4">
        <li>
            Authenticator app setups. Each person who used an authenticator app signs in without a
            code until they set it up again. Trusted devices are removed.
        </li>
        <li>
            The client secrets of sign-in providers (OIDC) that Nocturne stores. Nobody can sign in
            with such a provider until its client secret is entered again. The sign-in page does not
            show it. If no administrator can sign in another way, your site is in recovery mode.
        </li>
        <li>
            The identity of this server to other servers that link to it. Each of those servers must
            approve the new identity.
        </li>
        <li>Guest-link sessions. Each guest needs a new guest link.</li>
    </ul>
    <p class="text-muted-foreground mb-4">
        Your glucose data, treatments and settings stay in the database. You can set new database
        passwords, and this guide does that.
    </p>
    <p class="text-muted-foreground mb-8">
        You need a shell on the server. Nocturne stops for some minutes during these steps.
    </p>

    <h2 class="text-2xl font-bold mt-8 mb-4">Your setup</h2>
    <h3 class="text-base font-semibold mt-4 mb-3">How did you install Nocturne?</h3>
    <RouteChoice id="install" label="How did you install Nocturne?" options={INSTALL_ROUTES} fallback="install-script" />

    <InstallGuideBar steps={STEPS} />

    <StepHeading id="keys">Step 1: Make new keys and passwords</StepHeading>
    <p class="text-muted-foreground mb-4">
        This page made a file in your browser, with a new random value for each key and password.
        The values do not leave your browser. Download the file and keep a copy.
    </p>
    <EnvFileGenerator replacesLostFile />
    <p class="text-muted-foreground mb-8">
        The file holds only the values of a new installation. If you set other values, such as bot
        tokens or a different <code class={CODE}>POSTGRES_USERNAME</code>, add them to the file
        again.
    </p>

    <StepHeading id="file">Step 2: Put the file on your server</StepHeading>
    <p class="text-muted-foreground mb-4">
        Connect to your server and go to the folder of Nocturne:
    </p>
    <CodeBlock code={folderCommand} class="mb-4" />
    <p class="text-muted-foreground mb-4">Copy the file, and paste it into <code class={CODE}>.env</code>:</p>
    <CopyKeysFile keysStep="keys" />
    <CodeBlock code={editCommand} class="mb-8" />

    <StepHeading id="passwords">Step 3: Set the passwords in the database</StepHeading>
    <p class="text-muted-foreground mb-4">
        PostgreSQL still has the old passwords. These commands set the passwords from the new file.
        If you changed <code class={CODE}>POSTGRES_USERNAME</code>, use that name in place of
        <code class={CODE}>nocturne</code>.
    </p>
    <ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
        <li>
            If PostgreSQL is not running, start it alone:
            <CodeBlock code={postgresUpCommand} class="mt-2" />
        </li>
        <li>
            Let PostgreSQL accept connections from inside its container without a password:
            <CodeBlock code={allowLocalLogin} class="mt-2" />
        </li>
        <li>
            Set the new passwords.
            {#if guide.keysReady}
                The command holds the passwords from your file.
            {:else}
                When you download and save the file in Step 1, the command holds its passwords.
                Until then, replace each value in angle brackets with the value from the file.
            {/if}
            <CodeBlock code={resetPasswords} class="mt-2" />
        </li>
        <li>
            Delete the keys that the old <code class={CODE}>DATA_PROTECTION_KEY</code> encrypted, and
            the data that only they can read:
            <CodeBlock code={resetKeyRingCommand} class="mt-2" />
        </li>
        <li>
            Remove the line that you added:
            <CodeBlock code={removeLocalLogin} class="mt-2" />
        </li>
    </ol>

    <StepHeading id="start">Step 4: Start Nocturne</StepHeading>
    <p class="text-muted-foreground mb-4">
        {#if installScript}
            Run the installer on the server. It adds the settings of your installation to the new
            file, and does not change the keys and passwords in it. Then it starts Nocturne.
        {:else}
            Start Nocturne with the new values. If your Compose commands use
            <code class={CODE}>-f</code> arguments, add them.
        {/if}
    </p>
    <CodeBlock code={startCommand} class="mb-6" />
    <p class="text-muted-foreground mb-4">Then test your site:</p>
    <div class="mb-8">
        <ApiCheck />
    </div>

    <StepHeading id="secrets">Step 5: Enter your secrets again</StepHeading>
    <p class="text-muted-foreground mb-4">
        Sign in to <SiteLink />. Then enter again each secret that the old instance key protected:
    </p>
    <ul class="list-disc list-inside space-y-3 text-muted-foreground mb-8">
        <li>
            <strong class="text-foreground">Connectors.</strong> Enter the password of each
            connector, such as Dexcom or LibreLinkUp, at <SiteLink path="/settings/connectors" />.
        </li>
        <li>
            <strong class="text-foreground">Alert channels.</strong> Enter the secret of each
            Discord, webhook or other channel in your alerts at <SiteLink path="/alerts" />.
        </li>
        <li>
            <strong class="text-foreground">Sign-in providers.</strong> A platform administrator
            enters the client secret of each sign-in provider (OIDC) again. In Nocturne, go to
            Settings, Administration, Identity providers. The list shows which providers need their
            secret. Edit each of them.
        </li>
        <li>
            <strong class="text-foreground">Share links.</strong> To see a share link again, make a
            new one. See
            <a href={resolve("/docs/[...slug]", { slug: "sharing/public-link" })} class="text-primary hover:underline">Public share link</a>.
        </li>
        <li>
            <strong class="text-foreground">Bots.</strong> If you set bot tokens in the old file,
            add them to <code class={CODE}>.env</code> and start Nocturne again, as in Step 4.
        </li>
    </ul>

    <Callout type="tip" title="Keep a copy of the new file">
        <p>
            Keep the file from Step 1 with your database backups, in a location that is not this
            server. If you move Nocturne to a new server, it needs this file. See
            <a href={resolve("/docs/installation/move-server")} class="text-primary hover:underline">Move to another server</a>.
        </p>
    </Callout>

    <SupportNocturne />
</div>
