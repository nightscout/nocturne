#pragma warning disable ASPIREPIPELINES003 // Experimental container image APIs

using Aspire.Hosting.Docker.Resources.ServiceNodes;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Yarp;
using Yarp.ReverseProxy.Configuration;
using Aspire.Hosting.Yarp.Transforms;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Nocturne.Aspire.Host;
using Nocturne.Aspire.Host.Publishing;
using Nocturne.Aspire.Hosting;
using Nocturne.Core.Constants;
using Yarp.ReverseProxy.Transforms;
using PersistenceMode = Nocturne.Aspire.Host.PersistenceMode;

class Program
{
    static async Task Main(string[] args)
    {
        // The Aspire dashboard is off by default in run mode; turn it back on with
        // Aspire:OptionalServices:AspireDashboard:Enabled=true (apphost appsettings,
        // user-secrets or Aspire__OptionalServices__AspireDashboard__Enabled=true).
        // It has to be decided before the builder exists, hence the early read.
        var options = new DistributedApplicationOptions { Args = args };
        options.DisableDashboard = !IsDashboardEnabledBeforeBuild(options);
        var builder = DistributedApplication.CreateBuilder(options);

        // ------------------------------------------------------------------
        // Optional services (orchestration flags — not Aspire parameters).
        // Configured under "Aspire:OptionalServices" in apphost appsettings.
        // ------------------------------------------------------------------
        var includeDashboard = builder.Configuration.GetValue(
            DashboardEnabledKey,
            !builder.ExecutionContext.IsRunMode
        );
        var enableWatchtower = builder.Configuration.GetValue(
            "Aspire:OptionalServices:Watchtower:Enabled",
            false
        );
        // Bundled Caddy reverse proxy: terminates TLS with automatic Let's
        // Encrypt certificates (apex via HTTP-01, tenant subdomains on-demand),
        // requiring no DNS credentials. On by default in published deployments.
        // Disable to front Nocturne with your own reverse proxy — the gateway
        // then exposes plain HTTP for the external proxy to terminate TLS.
        var enableCaddy = builder.Configuration.GetValue(
            "Aspire:OptionalServices:Caddy:Enabled",
            true
        );

        var compose = builder.AddDockerComposeEnvironment("compose");
        if (!includeDashboard)
        {
            compose.WithDashboard(enabled: false);
        }

        // ------------------------------------------------------------------
        // Published compose defaults: restart policy and log rotation.
        // ------------------------------------------------------------------
        compose.ConfigureComposeFile(file =>
        {
            // Aspire declares the named volumes of its container resources only, and the API is a project.
            foreach (var probe in file.Services.Values.SelectMany(s => s.Volumes).Where(v => v.Source == PublishedStack.DiskProbeVolume))
                file.Volumes.TryAdd(PublishedStack.DiskProbeVolume, new Volume { Name = PublishedStack.DiskProbeVolume, Driver = "local" });

            foreach (var service in file.Services.Values)
            {
                service.Restart ??= "unless-stopped";
                service.Logging ??= new()
                {
                    Driver = "json-file",
                    Options = { ["max-size"] = "10m", ["max-file"] = "3" },
                };
            }
        });

        // ------------------------------------------------------------------
        // PostgreSQL: managed local container vs external/remote DB.
        // ------------------------------------------------------------------
        var useRemoteDb = builder.Configuration.GetValue("PostgreSql:UseRemoteDatabase", false);

        // Path from apphost out to the repository root. Computed early because
        // the Postgres container bind-mounts canonical init scripts from it,
        // and the web block below also needs it.
        var solutionRoot = Path.GetFullPath(
            Path.Combine(builder.AppHostDirectory, "..", "..", "..")
        );

        var persistence = WorktreeDetection.DetectPersistence(solutionRoot);
        Console.WriteLine($"[Nocturne.Aspire] Postgres persistence mode: {persistence}");

        IResourceBuilder<PostgresServerResource>? postgresServer = null;
        IResourceBuilder<PostgresDatabaseResource>? managedDatabase = null;
        IResourceBuilder<ParameterResource>? postgresAppPassword = null;
        IResourceBuilder<ParameterResource>? postgresMigratorPassword = null;
        IResourceBuilder<ParameterResource>? postgresWebPassword = null;
        string? remoteAppConnectionString = null;
        string? remoteMigratorConnectionString = null;
        string? remoteWebUri = null;
        var dbName =
            builder.Configuration["Parameters:postgres-database"]
            ?? ServiceNames.Defaults.PostgresDatabase;

        if (!useRemoteDb)
        {
            // Read from config explicitly: the AddParameter overload taking a value uses it
            // as-is and never consults "Parameters:postgres-username". POSTGRES_USER only
            // applies when a data volume is first initialised, so a volume created under
            // another bootstrap user would otherwise fail every health check once the
            // persistent container is recreated with the default.
            var postgresUsername = builder.AddParameter(
                ServiceNames.Parameters.PostgresUsername,
                builder.Configuration[$"Parameters:{ServiceNames.Parameters.PostgresUsername}"]
                    ?? ServiceNames.Defaults.PostgresUsername,
                secret: false
            ).WithPublishMetadata(
                "PostgreSQL bootstrap username",
                defaultValue: ServiceNames.Defaults.PostgresUsername);
            var postgresPasswordParameter = builder.AddParameter(
                ServiceNames.Parameters.PostgresPassword,
                new GenerateParameterDefault { MinLength = 32, Special = false },
                secret: true
            );
            // Stryker disable once String,Boolean : the AppHost entry point has no unit-test seam; the compose-bundle-drift job fails a changed description or required flag
            var postgresPassword = postgresPasswordParameter.WithPublishMetadata(
                "PostgreSQL bootstrap password",
                "Used only at first container start to create runtime roles",
                required: true);

            // Non-bootstrap role passwords. The Postgres container's init script reads them via
            // env vars and creates nocturne_migrator, nocturne_app and nocturne_web at first
            // container start.
            var postgresMigratorPasswordParameter = builder.AddParameter(
                ServiceNames.Parameters.PostgresMigratorPassword,
                secret: true
            );
            // Stryker disable once String,Boolean : the AppHost entry point has no unit-test seam; the compose-bundle-drift job fails a changed description or required flag
            postgresMigratorPassword = postgresMigratorPasswordParameter.WithPublishMetadata(
                "Migrator role password",
                "Password for nocturne_migrator: owns the schema, runs EF migrations",
                required: true);
            var postgresAppPasswordParameter = builder.AddParameter(
                ServiceNames.Parameters.PostgresAppPassword,
                secret: true
            );
            // Stryker disable once String,Boolean : the AppHost entry point has no unit-test seam; the compose-bundle-drift job fails a changed description or required flag
            postgresAppPassword = postgresAppPasswordParameter.WithPublishMetadata(
                "App role password",
                "Password for nocturne_app: runtime role, cannot bypass Row Level Security",
                required: true);
            var postgresWebPasswordParameter = builder.AddParameter(
                ServiceNames.Parameters.PostgresWebPassword,
                secret: true
            );
            // Stryker disable once String,Boolean : the AppHost entry point has no unit-test seam; the compose-bundle-drift job fails a changed description or required flag
            postgresWebPassword = postgresWebPasswordParameter.WithPublishMetadata(
                "Web role password",
                "Password for nocturne_web: bot-framework state, cannot bypass Row Level Security",
                required: true);

            // Container init lives in docs/postgres/container-init. Only
            // 00-init.sh is mounted into /docker-entrypoint-initdb.d so the
            // Postgres image runs it on first start. The BYO superuser
            // script lives at docs/postgres/bootstrap-roles.sql and is NOT
            // mounted — it intentionally refuses to run with its placeholder
            // passwords, which would abort container startup if picked up.
            var pgInitPath = Path.Combine(solutionRoot, "docs", "postgres", "container-init");

            var postgres = builder
                .AddPostgres(ServiceNames.PostgreSql + "-server")
                .WithImageTag(PublishedStack.PostgresImageTag)
                // max_connections: API pool 100 (PostgreSqlConfiguration.MaxPoolSize) + web pool 10 (@chat-adapter/state-pg's pg.Pool default)
                // + migrator 5 + superuser_reserved_connections 3 + 12 for operators and sibling tools = 130.
                // The stock 100 lets the API pool alone take every slot.
                // random_page_cost: the stock 4 prices a spinning disk. On an SSD, 1.1 took 11% off the median database time of
                // the AID metrics over a year. configuration.svx in the portal docs says how to set 4 back.
                .WithArgs(
                    "-c", "max_connections=130",
                    "-c", "random_page_cost=1.1")
                .WithUserName(postgresUsername)
                .WithPassword(postgresPassword)
                .WithBindMount(pgInitPath, "/docker-entrypoint-initdb.d", isReadOnly: true)
                // Force the Postgres image to create the Nocturne database at
                // container init, BEFORE /docker-entrypoint-initdb.d/ scripts
                // run, so 00-init.sh executes against the same database the
                // app will later connect to. Without this, POSTGRES_DB
                // defaults to POSTGRES_USER and the init script hands schema
                // ownership on the wrong database. Aspire's AddDatabase below
                // is a no-op once the database already exists.
                .WithEnvironment("POSTGRES_DB", dbName)
                .WithEnvironment("NOCTURNE_MIGRATOR_PASSWORD", postgresMigratorPassword)
                .WithEnvironment("NOCTURNE_APP_PASSWORD", postgresAppPassword)
                .WithEnvironment("NOCTURNE_WEB_PASSWORD", postgresWebPassword);

            if (persistence == PersistenceMode.Persistent)
            {
                postgres
                    .WithLifetime(ContainerLifetime.Persistent)
                    .WithDataVolume(ServiceNames.Volumes.PostgresData);
            }

            if (builder.ExecutionContext.IsRunMode
                && builder.Environment.IsDevelopment()
                && persistence == PersistenceMode.Persistent)
            {
                postgres.WithPgAdmin(pgAdmin => pgAdmin.WithHostPort(1611));
            }

            postgres.PublishAsDockerComposeService(
                (_, service) =>
                {
                    // Rewrite the init-scripts bind-mount source to a relative
                    // path. Without this, Aspire emits the dev-machine absolute
                    // path as a generated NOCTURNE_POSTGRES_SERVER_BINDMOUNT_0
                    // env var, which then has to be renamed in the release
                    // bundle. Hardcoding ./init in compose.yaml lets users drop
                    // 00-init.sh into ./init/ next to compose and removes the
                    // env var entirely.
                    var initVolume = service.Volumes.FirstOrDefault(v =>
                        v.Target == "/docker-entrypoint-initdb.d"
                    );
                    if (initVolume != null)
                    {
                        initVolume.Source = "./init";
                    }
                }
            );

            managedDatabase = postgres.AddDatabase(ServiceNames.PostgreSql, dbName);
            postgresServer = postgres;
            postgresUsername.WithParentRelationship(postgres);
            postgresPassword.WithParentRelationship(postgres);
            postgresMigratorPassword.WithParentRelationship(postgres);
            postgresAppPassword.WithParentRelationship(postgres);
            postgresWebPassword.WithParentRelationship(postgres);
        }
        else
        {
            remoteAppConnectionString = builder.Configuration.GetConnectionString(
                ServiceNames.PostgreSql
            );
            remoteMigratorConnectionString = builder.Configuration.GetConnectionString(
                $"{ServiceNames.PostgreSql}-migrator"
            );
            remoteWebUri = builder.Configuration.GetConnectionString(
                $"{ServiceNames.PostgreSql}-web"
            );

            if (
                string.IsNullOrWhiteSpace(remoteAppConnectionString)
                || string.IsNullOrWhiteSpace(remoteMigratorConnectionString)
                || string.IsNullOrWhiteSpace(remoteWebUri)
            )
            {
                throw new InvalidOperationException(
                    $"Remote database enabled but three connection strings must be provided: "
                        + $"'ConnectionStrings:{ServiceNames.PostgreSql}' (runtime app role), "
                        + $"'ConnectionStrings:{ServiceNames.PostgreSql}-migrator' (schema migrator role), and "
                        + $"'ConnectionStrings:{ServiceNames.PostgreSql}-web' (web bot-state role, postgresql:// URL). "
                        + "See docs/postgres/bootstrap-roles.sql to create the three roles."
                );
            }
        }

        // ------------------------------------------------------------------
        // Secret parameters. AddParameter handles dashboard prompting and
        // env var override (Parameters__name) for free.
        // ------------------------------------------------------------------
        // Generated and kept in user secrets on first run; a value already set there wins. Publish
        // leaves it blank in the .env template.
        // Stryker disable once Boolean : the AppHost entry point has no unit-test seam; the compose-bundle-drift job fails a flipped secret flag (INSTANCE_KEY leaves the installer's secret list), and Special only sets the character set of the value run mode generates
        var instanceKeyParameter = builder
            .AddParameter(
                ServiceNames.Parameters.InstanceKey,
                new GenerateParameterDefault { MinLength = 64, Special = false },
                secret: true);
        // Stryker disable once String,Boolean : the AppHost entry point has no unit-test seam; the compose-bundle-drift job fails a changed description or required flag
        var instanceKey = instanceKeyParameter.WithPublishMetadata(
            "Instance key",
            "Minimum 32 characters: used for JWT signing and service authentication",
            required: true);

        var dataProtectionKey = builder
            .AddParameter(
                ServiceNames.Parameters.DataProtectionKey,
                new GenerateParameterDefault { MinLength = 64, Special = false },
                secret: true)
            .WithPublishMetadata(
                "Data protection key",
                "Encrypts the keys that protect authenticator app secrets, sign-in provider (OIDC) client secrets and the server signing key. Keep a copy apart from database backups: without it, Nocturne does not start",
                required: true);

        // Discord bot credentials. Optional — only required if Discord bot
        // features are enabled for a deployment. Empty-string defaults let
        // AppHost start without requiring users to invent values they won't
        // use.
        var discordBotToken = builder.AddParameter("discord-bot-token", "", secret: true);
        var discordPublicKey = builder.AddParameter("discord-public-key", "", secret: false);
        var discordApplicationId = builder.AddParameter(
            "discord-application-id",
            "",
            secret: false
        );
        var discordClientSecret = builder.AddParameter("discord-client-secret", "", secret: true);

        // Platform base domain — the single hostname all services derive URLs from.
        // Production should set this to e.g. "nocturne.run" via user-secrets. Reaches the API and
        // SvelteKit as BASE_DOMAIN in publish mode only; run mode overrides it further down with a
        // value derived from the live gateway endpoint.
        // Stryker disable once String : the AppHost entry point has no unit-test seam; the compose-bundle-drift job fails a changed variable name, and publish leaves the value blank whatever the default
        var baseDomainParameter = builder.AddParameter("base-domain", "");
        // Stryker disable once String,Boolean : the AppHost entry point has no unit-test seam; the compose-bundle-drift job fails a changed description or required flag
        var baseDomain = baseDomainParameter.WithPublishMetadata(
            "Base domain",
            "The hostname tenant subdomains hang off, e.g. example.com or nocturne.example.com. At least two labels; not an IP address.",
            required: true);

        // CDN/proxy ranges the bundled Caddy will believe a client-address header from. Empty
        // means only the socket peer counts, which is right whenever Caddy is the outermost hop.
        // Loopback is never the peer of a proxied request, so the default trusts nothing.
        var trustedProxies = builder.AddParameter("trusted-proxies", "127.0.0.1/32")
            .WithPublishMetadata(
                "Trusted proxy ranges",
                "Space-separated CIDRs of a CDN in front of this deployment, e.g. Cloudflare's published ranges. Decides whose X-Forwarded-For header is believed; leave as-is unless a CDN is present, and never set it empty.",
                defaultValue: "127.0.0.1/32");

        // Sources allowed to frame the signed-in app. Empty forbids framing it; share links and
        // the clock face are frameable regardless (see security-headers.ts in the web app).
        var allowedFrameAncestors = builder.AddParameter("allowed-frame-ancestors", "", secret: false)
            .WithPublishMetadata(
                "Allowed frame ancestors",
                "Space-separated origins allowed to embed the signed-in app in an iframe, e.g. https://ha.example.com:8123 for a Home Assistant dashboard. Leave empty to forbid it; share links can always be embedded.");

        // One value for both containers, so the web app never sends what the settings turn off in the API.
        // Blank leaves the choice to the switch on the platform admin page.
        var pageCountsEnabled = builder.AddParameter("page-counts-enabled", "", secret: false)
            .WithPublishMetadata(
                "Count page views",
                "Leave empty to count how often each page of the app is opened per day, summed across all sites, with nothing about who opened it, until an administrator opts out of usage tracking. false never counts; true keeps counting on this server after an opt-out.",
                defaultValue: "");

        var installType = builder.AddParameter("nocturne-install-type", "docker", secret: false)
            .WithPublishMetadata(
                "Install type",
                "How this server was installed, for the usage report. Leave as-is; Podman is detected.",
                defaultValue: "docker");

        // Chat platform credentials. All optional — a deployment that only
        // uses Discord shouldn't need to supply Telegram/Slack/WhatsApp
        // values. Empty-string defaults let AppHost start cleanly; the
        // individual bot integrations no-op when their credentials are
        // absent.
        var telegramBotToken = builder.AddParameter("telegram-bot-token", "", secret: true);
        var telegramWebhookSecretToken = builder.AddParameter(
            "telegram-webhook-secret-token",
            "",
            secret: true
        );
        var slackBotToken = builder.AddParameter("slack-bot-token", "", secret: true);
        var slackSigningSecret = builder.AddParameter("slack-signing-secret", "", secret: true);
        var whatsappAccessToken = builder.AddParameter("whatsapp-access-token", "", secret: true);
        var whatsappVerifyToken = builder.AddParameter("whatsapp-verify-token", "", secret: true);
        var whatsappAppSecret = builder.AddParameter("whatsapp-app-secret", "", secret: true);
        var whatsappPhoneNumberId = builder.AddParameter(
            "whatsapp-phone-number-id",
            "",
            secret: false
        );
        var resendApiKey = builder.AddParameter("resend-api-key", "", secret: true);
        var resendFromAddress = builder.AddParameter("resend-from-address", "", secret: false);
        var resendFromName = builder.AddParameter("resend-from-name", "", secret: false);
        var resendWebhookSecret = builder.AddParameter("resend-webhook-secret", "", secret: true);

        // The Nightscout source an operator can name for the import page (ConfiguredMigrationSource in
        // the API). No publish metadata: with it, the installers would generate a value for the secrets.
        var migrationMode = builder.AddParameter("migration-mode", "", secret: false);
        var migrationNightscoutUrl = builder.AddParameter("migration-ns-url", "", secret: false);
        var migrationNightscoutSecret = builder.AddParameter("migration-ns-api-secret", "", secret: true);
        var migrationMongoConnection = builder.AddParameter("migration-mongo-connection-string", "", secret: true);
        var migrationMongoDatabase = builder.AddParameter("migration-mongo-database-name", "", secret: false);

        // OpenTelemetry export. Optional and off by default: the OTLP exporters
        // (API .NET SDK and web Node SDK) only start when the endpoint is set, so
        // an empty default means telemetry is collected in-process and dropped
        // with negligible overhead. Wired into the API and web containers in
        // publish mode only — in run mode Aspire injects its own dashboard
        // endpoint, which we must not override. Protocol defaults to grpc so the
        // .NET and Node SDKs agree (their out-of-the-box defaults differ).
        var otelExporterEndpoint = builder.AddParameter("otel-exporter-otlp-endpoint", "", secret: false)
            .WithPublishMetadata(
                "OpenTelemetry OTLP endpoint",
                "Collector URL to export metrics/traces/logs to, e.g. http://otel-collector:4317. Leave empty to disable telemetry.");
        var otelExporterProtocol = builder.AddParameter("otel-exporter-otlp-protocol", "grpc", secret: false)
            .WithPublishMetadata(
                "OpenTelemetry OTLP protocol",
                "grpc (port 4317) or http/protobuf (port 4318). Only used when the endpoint is set.",
                defaultValue: "grpc");

        // ------------------------------------------------------------------
        // Nocturne API
        // ------------------------------------------------------------------
        // Run mode: the API runs under its own dotnet watch, so the AppHost itself is not
        // watched and a rude edit restarts the API alone (see AddDotnetWatchProject). Its
        // host port is pinned to 1610 (main checkout only — worktrees stay dynamic) so dev
        // tooling and docs can target a stable http://localhost:1610 across restarts.
        //
        // Run mode is a dev tool: force Development so the dev-only surface
        // (api/v4/dev-only/*, seed-tenant, dashboard tenant commands) exists
        // regardless of shell environment. --no-launch-profile skips
        // launchSettings.json, and shell env propagation to the child process
        // is unreliable across restarts.
        //
        // Publish mode: the project resource, with the in-container listen port
        // pinned so the generated compose bakes a concrete
        // http://nocturne-api:8080 (mirrors the web service's fixed internal
        // port) instead of an empty NOCTURNE_API_PORT placeholder. This port is
        // never host-published — YARP is the only entry point. The bundle pins
        // Production rather than leaving it to the image default: the Development-only
        // surface must never be one stray variable away in a deployed stack.
        // A database elsewhere is not on this machine's disk.
        var probesDatabaseDisk = builder.ExecutionContext.IsPublishMode
            && managedDatabase != null && persistence == PersistenceMode.Persistent;
        IResourceBuilder<IResourceWithServiceDiscovery> api;
        if (builder.ExecutionContext.IsRunMode)
        {
            var watchedApi = builder
                .AddDotnetWatchProject(
                    ServiceNames.NocturneApi,
                    new Projects.Nocturne_API().ProjectPath,
                    Path.Combine(solutionRoot, "dev", "msbuild", "dev-fast.targets"))
                .WithHttpEndpoint(
                    name: "http",
                    port: persistence == PersistenceMode.Persistent ? 1610 : null)
                .WithAspNetCoreUrls("http")
                .WithHttpHealthCheck("/alive")
                .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development");

            AlertsNativeBuild.AddTo(builder, watchedApi, solutionRoot,
                AlertsNativeBuild.CommandRuns("cargo", "--version"));
            // Without a dashboard there is no collector, and the exporter would retry every second.
            if (includeDashboard)
            {
                watchedApi.WithOtlpExporter();
            }
            api = watchedApi;
        }
        else
        {
            api = builder
                .AddProject<Projects.Nocturne_API>(ServiceNames.NocturneApi, launchProfileName: null)
                .WithHttpEndpoint(name: "http", targetPort: 8080)
                .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Production")
                // Self-hosted stacks share a small box with Postgres and the web app. Under a 2 GB
                // limit on 2 vCPUs, workstation GC with a conserving heap held ~100 MiB less than
                // the per-core server GC at rest and ~250 MiB less at an overload peak, while
                // serving more of that overload, for ~10 ms more at the median under steady load.
                .WithEnvironment("DOTNET_gcServer", "0")
                .WithEnvironment("DOTNET_GCConserveMemory", "5")
                .PublishAsDockerComposeService((_, service) =>
                {
                    service.StopGracePeriod = ApplicationConstants.Shutdown.ContainerStopGracePeriod;
                    if (probesDatabaseDisk)
                        service.AddVolume(new Volume
                        {
                            Name = PublishedStack.DiskProbeVolume,
                            Type = "volume",
                            Source = PublishedStack.DiskProbeVolume,
                            Target = PublishedStack.DiskProbePath,
                            ReadOnly = true,
                        });
                })
                .WithRemoteImageName($"{PublishedStack.ImageRepository}/nocturne-api")
                .WithRemoteImageTag("latest")
                .WithPublishImageMetadata(
                    imageLabel: "API image",
                    imageDefault: $"{PublishedStack.ImageRepository}/nocturne-api:latest");
        }

        var apiEnvironment = (IResourceBuilder<IResourceWithEnvironment>)api;
        apiEnvironment.WithEnvironment(ServiceNames.ConfigKeys.InstanceKey, instanceKey);
        apiEnvironment.WithEnvironment(ServiceNames.ConfigKeys.DataProtectionKey, dataProtectionKey);
        apiEnvironment.WithEnvironment("Telemetry__PageCounts__Enabled", pageCountsEnabled);
        if (builder.ExecutionContext.IsPublishMode)
            apiEnvironment.WithEnvironment(ServiceNames.ConfigKeys.InstallType, installType);
        if (probesDatabaseDisk)
            apiEnvironment.WithEnvironment(PublishedStack.DiskProbeVariable, PublishedStack.DiskProbePath);

        // Operator-supplied OTLP export (publish mode only — run mode uses
        // Aspire's auto-injected dashboard endpoint). Empty endpoint = disabled.
        if (builder.ExecutionContext.IsPublishMode)
        {
            apiEnvironment.WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", otelExporterEndpoint)
                .WithEnvironment("OTEL_EXPORTER_OTLP_PROTOCOL", otelExporterProtocol);

            // In run mode a blank here would hide a value from the shell or the API's user secrets.
            apiEnvironment.WithEnvironment("MIGRATION_MODE", migrationMode)
                .WithEnvironment("MIGRATION_NS_URL", migrationNightscoutUrl)
                .WithEnvironment("MIGRATION_NS_API_SECRET", migrationNightscoutSecret)
                .WithEnvironment("MIGRATION_MONGO_CONNECTION_STRING", migrationMongoConnection)
                .WithEnvironment("MIGRATION_MONGO_DATABASE_NAME", migrationMongoDatabase);
        }

        if (
            managedDatabase != null
            && postgresServer != null
            && postgresAppPassword != null
            && postgresMigratorPassword != null
        )
        {
            ((IResourceBuilder<IResourceWithWaitSupport>)api).WaitFor(managedDatabase);
            apiEnvironment.WithNocturneDatabase(
                postgresServer,
                dbName,
                postgresAppPassword,
                postgresMigratorPassword
            );
        }
        else if (remoteAppConnectionString != null && remoteMigratorConnectionString != null)
        {
            apiEnvironment.WithNocturneRemoteDatabase(
                remoteAppConnectionString,
                remoteMigratorConnectionString
            );
        }
        else
        {
            throw new InvalidOperationException(
                "Database configuration error: neither managed nor remote database was configured."
            );
        }

        // The API reads its own Oidc/Platform/Jwt/etc. configuration directly
        // from its own appsettings.json + user-secrets. The host no longer
        // forwards those sections.

        // ------------------------------------------------------------------
        // Dev snapshot commands (dashboard buttons for export/import/sync)
        // ------------------------------------------------------------------
        if (builder.ExecutionContext.IsRunMode && postgresServer != null)
        {
            postgresServer.WithDevSnapshotCommands(api);
            postgresServer.WithListTenantsCommand(api);
            postgresServer.WithCreateTenantCommand(api);
            postgresServer.WithSeedTenantCommand(api);
            postgresServer.WithDeleteTenantCommand(api);
        }

        // Local base domain. An explicitly configured LocalDev:Domain (user-secret)
        // keeps its dedicated behavior: mkcert required, gateway on port 443, bare
        // domain in URLs. When unset, run mode falls back to nocturne.localhost on
        // the normal gateway port: browsers resolve *.localhost subdomains to
        // loopback without DNS or hosts-file setup, and the resulting WebAuthn
        // rp.id "nocturne.localhost" is valid on tenant subdomains — unlike
        // "localhost" itself, which browsers reject as a public suffix. That makes
        // tenant subdomains and passkey login work on a clean checkout.
        var customDomain = builder.Configuration["LocalDev:Domain"];
        var hasExplicitDomain = !string.IsNullOrEmpty(customDomain);
        if (!hasExplicitDomain && builder.ExecutionContext.IsRunMode)
        {
            customDomain = "nocturne.localhost";
        }

        // ------------------------------------------------------------------
        // Demo data service (optional)
        // ------------------------------------------------------------------
        var includeDemoService = builder.Configuration.GetValue(
            "Aspire:OptionalServices:DemoService:Enabled",
            true
        );

        if (includeDemoService)
        {
            builder.AddDemoService<Projects.Nocturne_Services_Demo>(
                api,
                managedDatabase,
                instanceKey,
                options =>
                {
                    if (!string.IsNullOrEmpty(customDomain))
                        options.DemoHost = $"demo.{customDomain}";
                }
            );
        }

        // ------------------------------------------------------------------
        // Web app (SvelteKit + integrated WebSocket bridge)
        // ------------------------------------------------------------------
        var webPackagePath = Path.Combine(solutionRoot, "src", "Web", "packages", "app");

        IResourceBuilder<T> ConfigureWebEnvironment<T>(IResourceBuilder<T> resource)
            where T : IResourceWithEnvironment, IResourceWithEndpoints
        {
            return resource
                .WithReference(api)
                .WithEnvironment("PUBLIC_API_URL", api.GetEndpoint("http"))
                .WithEnvironment("NOCTURNE_API_URL", api.GetEndpoint("http"))
                .WithEnvironment(ServiceNames.ConfigKeys.InstanceKey, instanceKey)
                .WithEnvironment("DISCORD_BOT_TOKEN", discordBotToken)
                .WithEnvironment("DISCORD_PUBLIC_KEY", discordPublicKey)
                .WithEnvironment("DISCORD_APPLICATION_ID", discordApplicationId)
                .WithEnvironment("DISCORD_CLIENT_SECRET", discordClientSecret)
                .WithEnvironment("BASE_DOMAIN", baseDomain)
                .WithEnvironment("ALLOWED_FRAME_ANCESTORS", allowedFrameAncestors)
                .WithEnvironment("PUBLIC_PAGE_COUNTS_ENABLED", pageCountsEnabled)
                // NOTE: BOT_LINK_HMAC_SECRET is not injected — oauth-state.ts
                // reuses INSTANCE_KEY (already wired above) to sign the
                // Discord OAuth2 state parameter. See src/Web/packages/app/
                // src/lib/server/bot/oauth-state.ts.
                .WithEnvironment("TELEGRAM_BOT_TOKEN", telegramBotToken)
                .WithEnvironment("TELEGRAM_WEBHOOK_SECRET_TOKEN", telegramWebhookSecretToken)
                .WithEnvironment("SLACK_BOT_TOKEN", slackBotToken)
                .WithEnvironment("SLACK_SIGNING_SECRET", slackSigningSecret)
                .WithEnvironment("WHATSAPP_ACCESS_TOKEN", whatsappAccessToken)
                .WithEnvironment("WHATSAPP_VERIFY_TOKEN", whatsappVerifyToken)
                .WithEnvironment("WHATSAPP_APP_SECRET", whatsappAppSecret)
                .WithEnvironment("WHATSAPP_PHONE_NUMBER_ID", whatsappPhoneNumberId)
                .WithEnvironment("RESEND_API_KEY", resendApiKey)
                .WithEnvironment("RESEND_FROM_ADDRESS", resendFromAddress)
                .WithEnvironment("RESEND_FROM_NAME", resendFromName)
                .WithEnvironment("RESEND_WEBHOOK_SECRET", resendWebhookSecret);
            // PUBLIC_DEFAULT_LANGUAGE comes from the web app's own .env.
            // OTEL_EXPORTER_OTLP_ENDPOINT: in run mode Aspire injects the
            // dashboard endpoint automatically; in publish mode the operator-
            // supplied otel-exporter-otlp-endpoint param is wired on the
            // publish-mode (dockerWeb) branch below.
        }

        IResourceBuilder<IResourceWithEndpoints> web;
        var devOptions = DevOptions.From(builder.Configuration);

        if (builder.ExecutionContext.IsRunMode)
        {
            if (devOptions.LiveSampleData)
                apiEnvironment.WithEnvironment("SampleData__Live", "true");

            var bridgePackagePath = Path.Combine(solutionRoot, "src", "Web", "packages", "bridge");
            var bridge = builder.AddPnpmApp(
                "nocturne-bridge-build",
                bridgePackagePath,
                scriptName: "build"
            );

            var viteWeb = JavaScriptHostingExtensions
                .AddViteApp(builder, ServiceNames.NocturneWeb, webPackagePath)
                .WithPnpm()
                .WithHttpHealthCheck("/health")
                .WaitFor(api)
                // WaitFor would deadlock a web restart: the one-shot build sits at Finished,
                // which WaitFor (waiting for Running) never accepts.
                .WaitForCompletion(bridge)
                .WithReference(bridge);

            ConfigureWebEnvironment(viteWeb);

            // Waited for so the first page anyone opens is the seeded dashboard, never /setup.
            if (devOptions.AutoSeed.Enabled)
            {
                var devSeed = builder.AddDevTenantSeed(
                    "nocturne-dev-seed", api, devOptions.AutoSeed.SampleDataDays);
                viteWeb.WaitForCompletion(devSeed);
                devSeed.WithParentRelationship(viteWeb);
            }

            // Run mode only: the backing controller exists only in Development.
            if (devOptions.AutoLogin)
            {
                viteWeb.WithEnvironment("NOCTURNE_DEV_AUTO_LOGIN", "true");
            }

            if (postgresServer != null && postgresWebPassword != null)
            {
                viteWeb.WithNocturneWebDatabase(postgresServer, dbName, postgresWebPassword);
            }
            else if (remoteWebUri != null)
            {
                viteWeb.WithNocturneWebRemoteDatabase(remoteWebUri);
            }
            bridge.WithParentRelationship(viteWeb);
            instanceKey.WithParentRelationship(viteWeb);
            web = viteWeb;
        }
        else
        {
            // Stryker disable once String : DockerfileResourceTests pins this path by reading the source, and no unit test builds the AppHost model
            var webImage = builder.AddDockerfile(ServiceNames.NocturneWeb, solutionRoot, "Dockerfile.web");
            var dockerWeb = webImage
                .WithHttpEndpoint(env: "PORT")
                .WaitFor(api)
                .PublishAsDockerComposeService((_, _) => { })
                .WithRemoteImageName($"{PublishedStack.ImageRepository}/nocturne-web")
                .WithRemoteImageTag("latest")
                .WithPublishImageMetadata(
                    imageLabel: "Web image",
                    imageDefault: $"{PublishedStack.ImageRepository}/nocturne-web:latest");

            ConfigureWebEnvironment(dockerWeb);

            // SvelteKit (adapter-node) needs to reconstruct the public origin when
            // running behind a reverse proxy. Derive it per-request from the edge's
            // forwarded headers rather than pinning a single static ORIGIN.
            //
            // A static ORIGIN=https://{baseDomain} is used unconditionally by
            // adapter-node, so its remote-function CSRF guard rejects any POST whose
            // browser Origin differs from that exact value — every tenant subdomain
            // (*.{baseDomain}) and any http/localhost/port access — with a 403
            // "Cross-site remote requests are forbidden" surfaced in the UI as
            // "Failed to execute remote function". Reading x-forwarded-proto/host
            // (set by Caddy and required of byo-proxy operators) makes the origin
            // match the actual host for the apex and every tenant subdomain alike.
            dockerWeb
                .WithEnvironment("PROTOCOL_HEADER", "x-forwarded-proto")
                .WithEnvironment("HOST_HEADER", "x-forwarded-host");

            // Operator-supplied OTLP export, mirroring the API. The web's Node
            // SDK (instrumentation.server.ts) starts only when the endpoint is
            // set. Run-mode (viteWeb) keeps Aspire's auto-injected endpoint.
            dockerWeb.WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", otelExporterEndpoint)
                .WithEnvironment("OTEL_EXPORTER_OTLP_PROTOCOL", otelExporterProtocol);

            if (postgresServer != null && postgresWebPassword != null)
            {
                dockerWeb.WithNocturneWebDatabase(postgresServer, dbName, postgresWebPassword);
            }
            else if (remoteWebUri != null)
            {
                dockerWeb.WithNocturneWebRemoteDatabase(remoteWebUri);
            }
            instanceKey.WithParentRelationship(dockerWeb);
            web = dockerWeb;
        }

        // API needs WEB_URL to POST chat bot alert dispatches to the SvelteKit app
        apiEnvironment.WithEnvironment("WEB_URL", web.GetEndpoint("http"));

        var webEndpoints = (IResourceBuilder<IResourceWithEndpoints>)web;

        // ------------------------------------------------------------------
        // YARP Gateway — single external HTTPS endpoint fronting all services.
        // Replaces per-resource dev certs and Vite proxy config.
        // ------------------------------------------------------------------
        var isWorktree = persistence == PersistenceMode.Ephemeral;

#pragma warning disable ASPIRECERTIFICATES001
        var gateway = builder.AddYarp("gateway");

        // Publish mode runs Nocturne's own gateway image (see GatewayHost in src/Gateway, also for why no
        // OTEL_EXPORTER_OTLP_* variable is passed here); run mode keeps the prebuilt one, which needs
        // no build. The compose image carries a default so an .env written before this variable existed
        // still resolves.
        if (builder.ExecutionContext.IsPublishMode)
        {
            const string gatewayImageDefault = "ghcr.io/nightscout/nocturne/nocturne-gateway:latest";
            var gatewayImage = builder
                .AddParameter("gateway-image", gatewayImageDefault)
                .WithPublishMetadata("Gateway image", defaultValue: gatewayImageDefault);
            gateway.PublishAsDockerComposeService((resource, service) =>
            {
                var placeholder = gatewayImage.Resource.AsEnvironmentPlaceholder(resource);
                service.Image = placeholder.Replace("}", $":-{gatewayImageDefault}}}");
            });
        }

        // The gateway is the externally-published edge only in run mode (dev TLS)
        // or when no bundled Caddy is present. With Caddy enabled in publish mode
        // it stays internal — Caddy is the sole host-published service and reaches
        // the gateway over the compose network as http://gateway:5000.
        if (builder.ExecutionContext.IsRunMode || !enableCaddy)
        {
            gateway.WithExternalHttpEndpoints();
        }

        if (builder.ExecutionContext.IsRunMode)
        {
            if (hasExplicitDomain)
            {
                var cert = MkcertHelper.EnsureCertificate(customDomain!);
                gateway.WithHttpsCertificate(cert);
            }
            else
            {
                // Default domain: use mkcert when available (trusted cert covering
                // *.nocturne.localhost); otherwise fall back to the ASP.NET dev
                // certificate, which only names localhost — tenant subdomains then
                // show a browser name-mismatch warning but remain functional.
                var cert = MkcertHelper.TryEnsureCertificate(customDomain!);
                if (cert != null)
                {
                    gateway.WithHttpsCertificate(cert);
                }
                else
                {
                    Console.WriteLine(
                        "[Nocturne.Aspire] mkcert not found — using the ASP.NET developer "
                        + $"certificate. Tenant subdomains (*.{customDomain}) will show a "
                        + "certificate warning; install mkcert for a trusted local cert.");
                    gateway.WithHttpsDeveloperCertificate();
                }
            }

            if (!isWorktree)
            {
                // Explicit custom domain → port 443 so URLs work without a port number.
                gateway.WithHttpsEndpoint(port: hasExplicitDomain ? 443 : 1612);
            }
        }
        else if (!enableCaddy)
        {
            // Publish mode with a bring-your-own reverse proxy: expose plain
            // HTTP for an external proxy (nginx/Traefik/Caddy) to terminate TLS in
            // front of the gateway.
            gateway.WithHostPort(PublishedStack.ProxyPort);
        }
        // else: the bundled Caddy service (added below) is the TLS-terminating
        // edge and the only host-published service. The gateway stays internal
        // and is reached over the compose network as http://gateway:5000.
#pragma warning restore ASPIRECERTIFICATES001

        // WebSocket activity timeout: YARP's default is too short for long-lived
        // Socket.IO connections. Set a generous timeout (5 min) so idle WebSocket
        // frames between Socket.IO pings (every 20s) don't cause premature
        // "transport close" disconnects.
        gateway.WithEnvironment(
            "REVERSEPROXY__CLUSTERS__cluster_nocturne-web__HTTPREQUEST__ACTIVITYTIMEOUT",
            "00:05:00"
        );

        // The forwarder and the hosting request lines log every request path, and some API routes
        // carry a credential as a path segment. Defaults only: an operator can still raise them.
        gateway.WithEnvironment("Logging__LogLevel__Yarp", "Warning");
        gateway.WithEnvironment("Logging__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics", "Warning");

        // In dev mode, YARP is the TLS-terminating edge proxy — it must Set
        // the X-Forwarded-* headers from its own connection info. In publish
        // mode, YARP sits behind an external reverse proxy (Caddy, nginx,
        // Traefik) that already sets these headers; using Set would overwrite
        // them (e.g. replacing X-Forwarded-Proto: https with http). Off
        // preserves the upstream headers so the API sees the correct scheme.
        var xForwardedAction = builder.ExecutionContext.IsRunMode
            ? ForwardedTransformActions.Set
            : ForwardedTransformActions.Off;

        // In publish mode, also keep the incoming Host on the proxied request.
        // With X-Forwarded Off, YARP's default Host rewrite (to the destination
        // service name) discards the only copy of the public host when nothing
        // is in front of the gateway — e.g. the byo-proxy bundle accessed
        // directly on the proxy port before a proxy is set up — leaving the API and the
        // web app to resolve tenants and reconstruct origins against
        // cluster-internal hostnames. Caddy and compliant byo proxies pass the
        // original Host through, so the preserved value always matches
        // X-Forwarded-Host when an edge is present. In run mode YARP already
        // Sets X-Forwarded-Host, and the Vite dev server validates Host, so the
        // default rewrite stays.
        var preserveOriginalHost = !builder.ExecutionContext.IsRunMode;

        // X-Forwarded-For is the one the API resolves an address from, and it follows the same
        // rule for a different reason: in run mode the gateway is the only hop, so it Sets the
        // peer it saw; in publish mode the edge in front (bundled Caddy, or the operator's proxy
        // in the byo bundle) has already overwritten the header with the client it resolved, and
        // appending the gateway's own peer here would bury that entry under a container address.
        // The API consumes one entry from the right, so whatever the edge writes must be the
        // client — an edge that appends to the caller's chain instead needs the API's
        // ForwardedHeaders:ForwardLimit raised to match its hop count.
        void ApplyEdgeTransforms(YarpRoute route)
        {
            route.WithTransformXForwarded("X-Forwarded-", xForwardedAction);
            if (preserveOriginalHost)
            {
                route.WithTransformUseOriginalHostHeader(true);
            }
        }

        gateway
            .WaitFor(api)
            .WaitFor(web)
            .WithConfiguration(yarp =>
            {
                // OIDC callback on apex → API (must come before /api/ → web catch-all)
                ApplyEdgeTransforms(yarp.AddRoute("/api/auth/oidc/{**catch-all}", api.GetEndpoint("http")));

                // OAuth endpoints → API (must bypass SvelteKit CSRF for external clients)
                ApplyEdgeTransforms(yarp.AddRoute("/api/oauth/{**catch-all}", api.GetEndpoint("http")));

                // Dev-only admin endpoints → API (not remote functions)
                ApplyEdgeTransforms(yarp.AddRoute("/api/v4/dev-only/{**catch-all}", api.GetEndpoint("http")));

                foreach (var version in new[] { "v1", "v2", "v3" })
                {
                    var route = yarp.AddRoute($"/api/{version}/{{**catch-all}}", api.GetEndpoint("http"));
                    route.WithMatchHeaders(new RouteHeader
                    {
                        Name = "Cookie",
                        Values = [],
                        Mode = HeaderMatchMode.NotExists,
                    });
                    ApplyEdgeTransforms(route);
                    foreach (var header in new[]
                    {
                        "X-Instance-Key",
                        "X-Instance-Service",
                        "X-Nocturne-Client-Ip",
                        "X-Nocturne-Client-Ip-Signature",
                    })
                        route.WithTransformRequestHeaderRemove(header);
                }

                // Platform-admin tenant-access grant → API (sets the .basedomain grant cookie on a
                // browser navigation; must come before /api/ → web catch-all)
                ApplyEdgeTransforms(yarp.AddRoute("/api/auth/platform-access/{**catch-all}", api.GetEndpoint("http")));
                ApplyEdgeTransforms(yarp.AddRoute("/api/auth/platform-access", api.GetEndpoint("http")));

                // Bot webhooks, remote functions → web
                ApplyEdgeTransforms(yarp.AddRoute("/api/{**catch-all}", webEndpoints.GetEndpoint("http")));

                // Bot account linking
                ApplyEdgeTransforms(yarp.AddRoute("/auth/bot/{**catch-all}", webEndpoints.GetEndpoint("http")));

                // API docs (Scalar UI) — served directly by the API via Scalar.AspNetCore
                ApplyEdgeTransforms(yarp.AddRoute("/scalar", api.GetEndpoint("http")));
                ApplyEdgeTransforms(yarp.AddRoute("/scalar/{**catch-all}", api.GetEndpoint("http")));
                ApplyEdgeTransforms(yarp.AddRoute("/openapi/{**catch-all}", api.GetEndpoint("http")));

                // OAuth/OIDC discovery endpoints → API
                ApplyEdgeTransforms(yarp.AddRoute("/.well-known/{**catch-all}", api.GetEndpoint("http")));

                // Legacy Nightscout /pebble (watchfaces, Loop, LoopFollow) → API. It sits
                // outside /api, so without this route the web fallback answers with the SPA
                // 404 page instead. Authorization is the API's default-deny fallback policy.
                ApplyEdgeTransforms(yarp.AddRoute("/pebble", api.GetEndpoint("http")));

                // SignalR hubs → API. The web dashboard reaches them through the web server's
                // bridge, but the browser extension, desktop widgets, the tray app and remote
                // followers negotiate against the public site URL, which the fallback sends to web.
                ApplyEdgeTransforms(yarp.AddRoute("/hubs/{**catch-all}", api.GetEndpoint("http")));

                // Fallback → web (includes Socket.IO websockets, HMR, all frontend routes)
                ApplyEdgeTransforms(yarp.AddRoute(webEndpoints.GetEndpoint("http")));
            });

        // ------------------------------------------------------------------
        // Caddy — bundled TLS-terminating edge (publish mode, opt-out).
        // Fronts the YARP gateway and obtains/renews Let's Encrypt certificates
        // automatically: the apex via HTTP-01, tenant subdomains on-demand
        // (gated by the API's /api/v4/platform/tls-authorize endpoint). No DNS
        // credentials required. Disable via Aspire:OptionalServices:Caddy or the
        // docker-compose.byo-proxy.yaml override to use your own reverse proxy.
        // ------------------------------------------------------------------
        if (builder.ExecutionContext.IsPublishMode && enableCaddy)
        {
            var caddyfilePath = Path.Join(builder.AppHostDirectory, "caddy", "Caddyfile");

            builder
                .AddContainer("caddy", PublishedStack.CaddyImage, PublishedStack.CaddyTag)
                .WithBindMount(caddyfilePath, "/etc/caddy/Caddyfile", isReadOnly: true)
                // Persist issued certificates and the ACME account across
                // restarts so we re-use certs instead of re-issuing (and risking
                // Let's Encrypt rate limits).
                .WithVolume("caddy-data", "/data")
                .WithVolume("caddy-config", "/config")
                .WithEnvironment("BASE_DOMAIN", baseDomain)
                .WithEnvironment("TRUSTED_PROXIES", trustedProxies)
                .WaitFor(gateway)
                .PublishAsDockerComposeService((_, service) =>
                {
                    // Caddy is the only host-published service: 80 (HTTP-01
                    // challenge + HTTP→HTTPS redirect) and 443 (HTTPS + HTTP/3).
                    service.Ports.Add("80:80");
                    service.Ports.Add("443:443");
                    service.Ports.Add("443:443/udp");

                    // Ship ./caddy/Caddyfile next to docker-compose.yaml rather
                    // than baking the dev-machine absolute path into a generated
                    // bind-mount env var (mirrors the postgres ./init rewrite).
                    var caddyfileMount = service.Volumes.FirstOrDefault(v =>
                        v.Target == "/etc/caddy/Caddyfile");
                    if (caddyfileMount != null)
                        caddyfileMount.Source = "./caddy/Caddyfile";
                });
        }

        // When a custom domain is configured, show the custom domain URL in the
        // Aspire dashboard instead of the raw localhost endpoint.
        if (builder.ExecutionContext.IsRunMode && !string.IsNullOrEmpty(customDomain))
        {
            gateway.WithUrlForEndpoint(
                "https",
                url =>
                {
                    url.DisplayText = customDomain;
                    url.Url =
                        url.Endpoint!.Port == 443
                            ? $"https://{customDomain}"
                            : $"https://{customDomain}:{url.Endpoint.Port}";
                }
            );
        }

        // Inject BaseDomain into the API and web so they can derive WebAuthn RP ID,
        // tenant URLs, bot links, etc. In run mode, derive from the gateway's live
        // HTTPS endpoint. In publish mode, use the base-domain parameter.
        // Consumers expect a bare host:port (e.g. "localhost:1612"),
        // not a full URL — they prepend the scheme themselves.
        if (!builder.ExecutionContext.IsRunMode)
        {
            // Publish mode: inject from the user-supplied parameter
            apiEnvironment.WithEnvironment("BASE_DOMAIN", baseDomain);
        }

        if (builder.ExecutionContext.IsRunMode)
        {
            // An explicit domain outside a worktree runs on 443, so URLs omit the
            // port; otherwise the gateway port (1612, or dynamic in a worktree)
            // must be carried in BASE_DOMAIN — consumers build URLs (and strip
            // the port for the WebAuthn rp.id) from it.
            var gatewayEndpoint = gateway.GetEndpoint("https");
            var baseDomainExpr = hasExplicitDomain && !isWorktree
                ? ReferenceExpression.Create($"{customDomain}")
                : ReferenceExpression.Create(
                    $"{customDomain}:{gatewayEndpoint.Property(EndpointProperty.Port)}"
                );

            // Single source of truth for both API and web
            apiEnvironment.WithEnvironment("BASE_DOMAIN", baseDomainExpr);

            ((IResourceBuilder<IResourceWithEnvironment>)web).WithEnvironment(
                "BASE_DOMAIN",
                baseDomainExpr
            );

            var hmrHost = !string.IsNullOrEmpty(customDomain) ? customDomain : "localhost";
            ((IResourceBuilder<IResourceWithEnvironment>)web)
                .WithEnvironment(
                    "VITE_HMR_CLIENT_PORT",
                    gatewayEndpoint.Property(EndpointProperty.Port)
                )
                .WithEnvironment("VITE_HMR_HOST", hmrHost);

            // Show the gateway URL on the web resource in the Aspire dashboard
            // so users can click through to the app via the HTTPS gateway.
            if (hasExplicitDomain && !isWorktree)
            {
                web.WithUrl($"https://{customDomain}", customDomain);
            }
            else
            {
                web.WithUrl(
                    ReferenceExpression.Create(
                        $"https://{customDomain}:{gatewayEndpoint.Property(EndpointProperty.Port)}"
                    ),
                    "Gateway"
                );
            }

            if (devOptions.AutoSeed.Enabled)
            {
                // Read from the allocated port: an explicit domain is on 443 only outside a worktree.
                var devTenantHost = $"{DevTenantSeeder.Slug}.{customDomain}";
                gateway.WithUrls(context => context.Urls.Add(new ResourceUrlAnnotation
                {
                    Url = gatewayEndpoint.Port == 443
                        ? $"https://{devTenantHost}"
                        : $"https://{devTenantHost}:{gatewayEndpoint.Port}",
                    DisplayText = "Dev tenant (if seeded)",
                }));
            }

            // Warn if custom domain doesn't resolve (no-op for *.localhost,
            // which browsers resolve themselves).
            if (!string.IsNullOrEmpty(customDomain))
            {
                var port = isWorktree ? 0 : hasExplicitDomain ? 443 : 1612;
                MkcertHelper.WarnIfDomainUnresolvable(customDomain, port);
            }
        }

        // ------------------------------------------------------------------
        // Watchtower (optional)
        // ------------------------------------------------------------------
        if (enableWatchtower)
        {
            // The API's release check reads Watchtower's read-only HTTP API (history, config) over
            // the stack network to tell owners when an update installs. Watchtower reports neither
            // its interval nor its next run, so both containers take the interval from one value.
            // Leaving the update endpoint off keeps the periodic polls running. The published
            // compose turns the endpoints on only when the token is set
            // (PortainerComposePublisherExtensions.GateWatchtowerApiOnToken).
            var watchtowerApiToken = builder
                .AddParameter(
                    "watchtower-api-token",
                    new GenerateParameterDefault { MinLength = 32, Special = false },
                    secret: true)
                .WithPublishMetadata(
                    "Watchtower API token",
                    "Optional. Any random string, e.g. from openssl rand -hex 24. Lets the API read when Watchtower last checked for updates, so update notices show the install time.");
            var watchtowerPollInterval = builder.AddParameter("watchtower-poll-interval", "86400")
                .WithPublishMetadata(
                    "Watchtower poll interval",
                    "Seconds between Watchtower's checks for new images. The API uses it to tell owners when an update installs.",
                    defaultValue: "86400");

            const string dockerSocket = "/var/run/docker.sock";
            var dockerSocketPath = builder
                .AddParameter("docker-socket-path", dockerSocket)
                .WithPublishMetadata(
                    "Docker socket path",
                    "The socket on the host that Watchtower uses to update the containers. For Podman as root: /run/podman/podman.sock. For Podman without root: /run/user/<your user ID>/podman/podman.sock.",
                    defaultValue: dockerSocket);

            builder
                .AddContainer("watchtower", "ghcr.io/nicholas-fedor/watchtower", "latest")
                .WithBindMount(dockerSocket, dockerSocket)
                .WithEnvironment("WATCHTOWER_CLEANUP", "true")
                .WithEnvironment("WATCHTOWER_POLL_INTERVAL", watchtowerPollInterval)
                .WithEnvironment("WATCHTOWER_INCLUDE_STOPPED", "false")
                .WithEnvironment("WATCHTOWER_REVIVE_STOPPED", "false")
                // Podman reports a swappiness of 0 that nobody set, and then refuses to start the new
                // container with it. Docker reports none.
                .WithEnvironment("WATCHTOWER_DISABLE_MEMORY_SWAPPINESS", "true")
                .WithEnvironment("WATCHTOWER_HTTP_API_ENDPOINTS", "history,config")
                .WithEnvironment("WATCHTOWER_HTTP_API_TOKEN", watchtowerApiToken)
                .PublishAsDockerComposeService((resource, service) =>
                {
                    // The default keeps an .env from before this variable working.
                    var placeholder = dockerSocketPath.Resource.AsEnvironmentPlaceholder(resource);
                    service.Volumes.Single(volume => volume.Target == dockerSocket).Source =
                        placeholder.Replace("}", $":-{dockerSocket}}}");
                    // SELinux keeps a confined container off the socket. The socket already gives
                    // control of the host, so the confinement protects nothing here.
                    service.SecurityOpt.Add("label=disable");
                });

            apiEnvironment
                .WithEnvironment("ReleaseCheck__Watchtower__Token", watchtowerApiToken)
                .WithEnvironment("ReleaseCheck__Watchtower__PollIntervalSeconds", watchtowerPollInterval);
        }

        // These steps depend on the "publish-compose" pipeline step, which only
        // exists in publish mode: AddDockerComposeEnvironment does not add the
        // environment resource (the step's provider) to the model in run mode, so
        // registering them in run mode fails pipeline validation during startup.
        if (builder.ExecutionContext.IsPublishMode)
        {
            builder.AddMermaidDiagramPublisher();
            builder.AddPortainerComposePublisher();
            builder.AddByoProxyComposePublisher();
            builder.AddPostgresDataComposePublisher();
            builder.AddInstallScriptPublisher();
            builder.AddHomeAssistantAppPublisher();
        }

        var app = builder.Build();
        await app.RunAsync();
    }

    private const string DashboardEnabledKey = "Aspire:OptionalServices:AspireDashboard:Enabled";

    /// <summary>
    /// Reads <see cref="DashboardEnabledKey"/> from the sources the builder will load, with the
    /// same run/publish rule it applies (<c>--operation</c> / <c>--publisher</c>). Publish mode
    /// always reports true: there the flag decides the compose file's dashboard service, not
    /// whether this process starts one.
    /// </summary>
    private static bool IsDashboardEnabledBeforeBuild(DistributedApplicationOptions options)
    {
        var args = options.Args ?? [];
        var environment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? "Production";
        var contentRoot = options.ProjectDirectory ?? Directory.GetCurrentDirectory();
        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(contentRoot, "appsettings.json"), optional: true)
            .AddJsonFile(Path.Combine(contentRoot, $"appsettings.{environment}.json"), optional: true)
            .AddUserSecrets(typeof(Program).Assembly, optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args, new Dictionary<string, string>
            {
                ["--operation"] = "AppHost:Operation",
                ["--publisher"] = "Publishing:Publisher",
            })
            .Build();

        var isPublish = string.Equals(config["AppHost:Operation"], "publish", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(config["Publishing:Publisher"]);
        return isPublish || config.GetValue(DashboardEnabledKey, false);
    }
}
