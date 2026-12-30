using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.AppPush;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Seeding;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// Runs the API in-process on a real Kestrel port against a database of its own on
/// <see cref="SharedPostgres"/> (production role bootstrap, migrated schema), shared by every test
/// in one of the <see cref="ApiIntegrationShards"/>; each shard runs its own.
/// </summary>
/// <remarks>
/// This used to boot the whole Aspire AppHost, which never completes on GitHub runners and
/// stands up far more than these tests talk to. The API runs as Development, as the AppHost ran
/// it, and listens on a real socket so HttpClient and SignalR connect exactly as external clients
/// do. Its <c>BASE_DOMAIN</c> is <c>localhost:1612</c>, not <c>localhost:{port}</c>: the setting
/// <see cref="CreateFactory"/> passes loses to <c>appsettings.example.json</c>, which
/// <c>Program.cs</c> adds after it. Tenant hosts resolve all the same, since the subdomain is read
/// without the port, and <see cref="AuthTestHelpers.GetBaseDomain"/> gives the host and port the
/// API listens on. A URL the API builds from its base domain names a port nothing listens on.
/// <para>
/// The API serves nothing tenant-scoped on the apex of an instance with no tenant, so the fixture
/// seeds one through the dev-only seed endpoint, as the e2e suite does, and every client it hands
/// out addresses that tenant's host. A test that seeds further tenants addresses them by their own
/// host; <see cref="CleanupDatabaseAsync"/> removes them again.
/// </para>
/// </remarks>
public class ApiIntegrationTestFixture : IAsyncLifetime
{
    public sealed class ControllableDemoModeService : IDemoModeService
    {
        public bool IsEnabled { get; set; }
        public bool IsConfigured => IsEnabled;
        public string? ServiceUrl => null;
    }

    /// <summary>
    /// The <see cref="IAccountLinkRoute"/> the API reads, which answers as its link delivery does
    /// unless a test sets <see cref="Configured"/>. Only readers of the route see the override; the
    /// delivery itself still sends nothing.
    /// </summary>
    public sealed class ControllableAccountLinkRoute : IAccountLinkRoute
    {
        internal IAccountLinkRoute? Delivery { get; set; }

        /// <summary>The answer in place of the delivery's, or null for the delivery's own.</summary>
        public bool? Configured { get; set; }

        public bool IsConfigured => Configured ?? Delivery?.IsConfigured ?? false;
    }

    /// <summary>The push sender the API runs with. It keeps what it is given, and is off unless a test turns it on.</summary>
    public sealed class ControllableAppPushSender : IAppPushSender
    {
        public bool CanSend { get; set; }

        public DateTimeOffset? HeldUntil(string environment) => null;

        public ConcurrentQueue<AppPush> Sent { get; } = new();

        /// <summary>What each push waits for, or null for none.</summary>
        public Task? Answering { get; set; }

        public async Task<AppPushResult> SendAsync(AppPush push, CancellationToken ct)
        {
            Sent.Enqueue(push);
            await (Answering ?? Task.CompletedTask).WaitAsync(ct);
            return new AppPushResult(AppPushOutcome.Sent);
        }
    }

    /// <summary>The instance key the API runs with.</summary>
    public const string InstanceKey = "test-secret-for-integration-tests";

    /// <summary>The slug of the tenant the fixture seeds.</summary>
    public const string TenantSlug = "integration";

    /// <summary>
    /// The <c>api-secret</c> header value that authenticates as the tenant's owner, which
    /// <see cref="CleanupDatabaseAsync"/> restores as a legacy-secret grant before every test.
    /// </summary>
    public const string ApiSecret = "test-secret-for-integration-tests";

    private WebApplicationFactory<Nocturne.API.Program>? _factory;
    private TestDatabase? _database;

    public ControllableDemoModeService DemoModeService { get; } = new();

    public ControllableAccountLinkRoute LinkRoute { get; } = new();

    public ControllableAppPushSender PushSender { get; } = new();

    /// <summary>
    /// The clock the API issues and validates JWTs on, and nothing else. A test shifts it to age a
    /// token without waiting out its lifetime.
    /// </summary>
    public OffsetClock JwtClock { get; } = new();

    internal CleanupEvaluationGate AlertEvaluations { get; } = new();

    public string ApiBaseUrl { get; private set; } = string.Empty;

    /// <summary>The seeded tenant.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>The seeded tenant's owner, whom <see cref="ApiSecret"/> authenticates as.</summary>
    public Guid OwnerSubjectId { get; private set; }

    /// <summary>The seeded tenant's host, <c>{slug}.localhost:{port}</c>.</summary>
    public string TenantHost { get; private set; } = string.Empty;

    /// <summary>A client for the API with no credentials.</summary>
    public HttpClient ApiClient { get; private set; } = null!;

    /// <summary>The running API's services.</summary>
    public IServiceProvider Services =>
        _factory?.Services ?? throw new InvalidOperationException("The API has not started.");

    /// <summary>
    /// A new client for <paramref name="resourceName"/>, which must be the API: it is the only
    /// service this fixture runs. It addresses the seeded tenant's host; set
    /// <c>DefaultRequestHeaders.Host</c> to address another.
    /// </summary>
    public HttpClient CreateHttpClient(string resourceName, string? endpointName = null)
    {
        var client = CreateApexClient(resourceName);
        client.DefaultRequestHeaders.Host = TenantHost;
        return client;
    }

    /// <summary>
    /// A new client over <paramref name="handler"/> (to hold cookies or see redirects), set up as
    /// <see cref="CreateHttpClient(string, string?)"/> sets one up.
    /// </summary>
    public HttpClient CreateHttpClient(HttpMessageHandler handler)
    {
        if (handler is HttpClientHandler { UseCookies: true } cookies)
        {
            cookies.UseCookies = false;
            handler = new SecureCookieHandler(cookies.CookieContainer, CookieOrigin) { InnerHandler = cookies };
        }

        var client = new HttpClient(handler) { BaseAddress = new Uri(ApiBaseUrl) };
        client.DefaultRequestHeaders.Host = TenantHost;
        PresentNewClientAddress(client);
        return client;
    }

    /// <summary>
    /// The origin cookies for the seeded tenant are kept under: its host over https, since the API
    /// marks its session cookies <c>Secure</c> and a <see cref="CookieContainer"/> sends those only
    /// to an https URI, while the fixture serves plain http.
    /// </summary>
    public Uri CookieOrigin => new($"https://{TenantHost}");

    /// <summary>
    /// Keeps a handler's cookies against <see cref="CookieOrigin"/> in place of the http URI the
    /// request actually goes to.
    /// </summary>
    private sealed class SecureCookieHandler(CookieContainer cookies, Uri origin) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var header = cookies.GetCookieHeader(origin);
            if (header.Length > 0)
                request.Headers.Add("Cookie", header);

            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var setCookie in setCookies)
                    cookies.SetCookies(origin, setCookie);
            }

            return response;
        }
    }

    /// <summary>A new client for the API's apex host, which resolves no tenant.</summary>
    public HttpClient CreateApexClient(string resourceName = ServiceNames.NocturneApi)
    {
        if (resourceName != ServiceNames.NocturneApi)
        {
            throw new ArgumentException($"Only {ServiceNames.NocturneApi} runs in this fixture, not {resourceName}.", nameof(resourceName));
        }

        var client = new HttpClient { BaseAddress = new Uri(ApiBaseUrl) };
        PresentNewClientAddress(client);
        return client;
    }

    private int _clientAddressCount;

    /// <summary>
    /// Gives <paramref name="client"/> a client address of its own, signed with the instance key
    /// as the web server signs the address it forwards (<c>ClientAddressResolver</c>). Every request
    /// otherwise arrives from loopback, one partition of the per-client rate limits, so the suite
    /// as a whole would exhaust a limit no single test comes near.
    /// </summary>
    private void PresentNewClientAddress(HttpClient client)
    {
        var n = Interlocked.Increment(ref _clientAddressCount);
        var address = new IPAddress([10, (byte)(n >> 16), (byte)(n >> 8), (byte)n]).ToString();

        client.DefaultRequestHeaders.Remove(ServiceNames.Headers.ClientIp);
        client.DefaultRequestHeaders.Remove(ServiceNames.Headers.ClientIpSignature);
        client.DefaultRequestHeaders.Add(ServiceNames.Headers.ClientIp, address);
        client.DefaultRequestHeaders.Add(ServiceNames.Headers.ClientIpSignature, ClientAddressSignature.Of(address, InstanceKey));
    }

    /// <summary>How many ports <see cref="InitializeAsync"/> tries before it gives up.</summary>
    private const int StartAttempts = 5;

    /// <summary>
    /// The app pool's ceiling per host. Every API and parity shard runs a host against the one
    /// <see cref="SharedPostgres"/> server, whose <c>max_connections</c> the default of 100 per host
    /// would exceed.
    /// </summary>
    internal const int MaxPoolSize = 40;

    public async Task InitializeAsync()
    {
        _database = await SharedPostgres.CreateMigratedDatabaseAsync("api_integration");

        // The port is chosen before the host is built, since BASE_DOMAIN and the CORS origins the API
        // reads at startup carry it, so Kestrel cannot bind port 0. The probe releases the port before
        // Kestrel binds it, and another host or a container can take it in between.
        for (var attempt = 1; _factory is null; attempt++)
        {
            var port = NextPort();
            var factory = CreateFactory(_database, port);
            try
            {
                factory.StartServer();
            }
            catch (IOException ex) when (IsPortTaken(ex) && attempt < StartAttempts)
            {
                await factory.DisposeAsync();
                continue;
            }

            _factory = factory;
            ApiBaseUrl = $"http://localhost:{port}";
            TenantHost = $"{TenantSlug}.localhost:{port}";
        }

        using var apex = CreateApexClient();
        using var probe = await apex.GetAsync("/alive");
        if (!probe.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"The API at {ApiBaseUrl} answered /alive with {(int)probe.StatusCode}: {probe.Headers} "
                + await probe.Content.ReadAsStringAsync());
        }

        using var seed = await apex.PostAsJsonAsync(
            "/api/v4/dev-only/admin/seed-tenant",
            new DevSeedTenantRequest(TenantSlug, "Integration", "integration-owner"));
        if (!seed.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Seeding tenant '{TenantSlug}' answered {(int)seed.StatusCode}: " + await seed.Content.ReadAsStringAsync());
        }

        var seeded = await seed.Content.ReadFromJsonAsync<DevSeedTenantResponse>()
            ?? throw new InvalidOperationException("The seed-tenant response had no body.");
        TenantId = seeded.TenantId;
        OwnerSubjectId = seeded.SubjectId;

        ApiClient = CreateHttpClient(ServiceNames.NocturneApi);
        await CleanupDatabaseAsync();

        // Fail here, once, rather than in every test's setup when the tenant host is unusable.
        using var status = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status");
        status.Headers.Add("api-secret", ApiSecret);
        using var statusResponse = await ApiClient.SendAsync(status);
        if (!statusResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"The seeded tenant at {TenantHost} answered /api/v1/status with {(int)statusResponse.StatusCode}: "
                + await statusResponse.Content.ReadAsStringAsync());
        }
    }

    public async Task DisposeAsync()
    {
        ApiClient?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    /// <summary>
    /// The connection string for <paramref name="resourceName"/>. Tests seed and inspect rows
    /// directly, across tenants, so they get the bootstrap superuser.
    /// </summary>
    public Task<string?> GetConnectionStringAsync(string resourceName) =>
        Task.FromResult<string?>(resourceName == ServiceNames.PostgreSql ? _database?.SuperuserConnectionString : null);

    /// <summary>The runtime role's connection string, which row level security binds.</summary>
    public string AppConnectionString =>
        _database?.AppConnectionString ?? throw new InvalidOperationException("The database has not been created.");

    /// <summary>The migrator role's connection string, which owns the schema and row level security still binds.</summary>
    public string MigratorConnectionString =>
        _database?.MigratorConnectionString ?? throw new InvalidOperationException("The database has not been created.");

    /// <summary>
    /// A context from the API's own factory (the runtime role, with the interceptor that carries
    /// the tenant to row level security) pinned to <paramref name="tenantId"/>, for seeding rows
    /// through the entities.
    /// </summary>
    public NocturneDbContext CreateDbContext(Guid tenantId)
    {
        var context = Services.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContext();
        context.TenantId = tenantId;
        return context;
    }

    /// <summary>
    /// Truncates the data tables and removes every tenant but the seeded one, for a clean slate
    /// between tests, then restores the <see cref="ApiSecret"/> grant.
    /// </summary>
    public async Task CleanupDatabaseAsync()
    {
        if (_database is not null)
            await AlertEvaluations.ExcludingAsync(() => EmptyDatabaseAsync(_database));
    }

    private async Task EmptyDatabaseAsync(TestDatabase database)
    {
        await using var conn = new NpgsqlConnection(database.SuperuserConnectionString);
        await conn.OpenAsync();

        // Refuse a stale list outright: a table dropped from the schema otherwise fails every
        // test with the same error, far from its cause.
        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT t FROM unnest(@tables) AS t WHERE to_regclass('public.' || t) IS NULL";
            check.Parameters.AddWithValue("tables", DataTables);
            var missing = new List<string>();
            await using (var reader = await check.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                    missing.Add(reader.GetString(0));
            }

            if (missing.Count > 0)
                throw new InvalidOperationException($"{nameof(DataTables)} names tables the schema no longer has: {string.Join(", ", missing)}");
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"TRUNCATE TABLE {string.Join(", ", DataTables)} CASCADE";
            await cmd.ExecuteNonQueryAsync();
        }

        await conn.ExecuteAsync("DELETE FROM tenants WHERE id <> @id", ("id", TenantId));

        // Back to the seeded tenant as the seed left it: active, its owner and Public its only
        // members, the owner holding a passkey. Tests deactivate it, delete passkeys and add
        // members without one, and any of those leaves every later test facing the setup gate.
        await conn.ExecuteAsync(
            """
            UPDATE tenants SET is_active = true WHERE id = @tenant;
            DELETE FROM tenant_members m USING subjects s
            WHERE m.subject_id = s.id AND m.tenant_id = @tenant
              AND m.subject_id <> @owner AND NOT s.is_system_subject;
            INSERT INTO passkey_credentials (id, subject_id, credential_id, public_key, sign_count, transports, label, created_at)
            SELECT @passkey, @owner, @credential, @credential, 0, '{}', 'integration fixture', now()
            WHERE NOT EXISTS (SELECT 1 FROM passkey_credentials WHERE subject_id = @owner);
            """,
            ("tenant", TenantId), ("owner", OwnerSubjectId), ("passkey", Guid.CreateVersion7()),
            ("credential", Guid.NewGuid().ToByteArray()));

        await ClearApiCachesAsync(Services, TenantId);

        await AuthTestHelpers.SeedApiSecretGrantAsync(conn, TenantId, OwnerSubjectId, ApiSecret);

        // The shared client starts every test as a client the rate limits have not seen.
        if (ApiClient is not null)
            PresentNewClientAddress(ApiClient);
    }

    /// <summary>
    /// Drops every in-memory cache the API holds (tenant resolution by slug, the tenant caches
    /// behind <see cref="ITenantCache"/>, therapy settings and timezones): each is derived from
    /// rows a cleanup truncates, so otherwise a test reads what the previous one cached. The
    /// distributed tier is keyed by tenant and the local tier sits in the same memory cache.
    /// </summary>
    internal static async Task ClearApiCachesAsync(
        IServiceProvider services, Guid tenantId, CancellationToken cancellationToken = default)
    {
        ((MemoryCache)services.GetRequiredService<IMemoryCache>()).Clear();

        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ITenantCache>()
            .RemoveTenantAsync(tenantId, cancellationToken);
    }

    /// <summary>The tables <see cref="CleanupDatabaseAsync"/> empties between tests.</summary>
    private static string[] DataTables => [.. RecordTables, .. CredentialTables, .. TeamTables];

    /// <summary>
    /// The tables holding a tenant's records, as opposed to its members and their credentials.
    /// </summary>
    internal static readonly string[] RecordTables =
    [
        "alert_deliveries",
        "alert_instances",
        "alert_excursions",
        "alert_invites",
        "alert_rule_channels",
        "alert_condition_timers",
        "alert_condition_not_true",
        "alert_tracker_state",
        "alert_hold_backs",
        "alert_evaluated_readings",
        "alert_rules",
        "dnd_windows",
        "tenant_alert_settings",
        "relay_notice_deliveries",
        "tracker_instances",
        "tracker_presets",
        "tracker_definitions",
        "in_app_notifications",
        "notification_bell_mutes",
        "settings",
        "ui_settings",
        "myfitnesspal_matching_settings",
        "exercise_adjustment_settings",
        "site_rotation_settings",
        "glucose_processing_settings",
        "sample_data_timelines",
        "foods",
        // The v4 records the legacy entries, treatments and profile endpoints decompose into.
        "sensor_glucose",
        "meter_glucose",
        "calibrations",
        "bg_checks",
        "boluses",
        "bolus_calculations",
        "carb_intakes",
        "temp_basals",
        "basal_injections",
        "site_placements",
        "aid_configurations",
        "notes",
        "rejected_uploads",
        "connector_unread_records",
        "report_specs",
        "goal_events",
        "goals",
        "device_events",
        "state_spans",
        "profile_activations",
        "linked_records",
        "therapy_settings",
        "recreation_blocks",
        "basal_schedules",
        "carb_ratio_schedules",
        "sensitivity_schedules",
        "target_range_schedules",
        "remote_control_registrations",
        "remote_control_changes",
        "aps_snapshots",
        "pump_snapshots",
        "uploader_snapshots",
        "device_status_extras",
        "sensor_state_reports",
        // The devices those records are attributed to: a device one test registers would otherwise
        // show up in a later test's device reads and attributions.
        "patient_devices",
        "devices",
        // The insulins a test sets give a later test's insulin on board an action time it never set.
        "patient_insulins",
        "patient_records",
        "timezone_timeline",
        // The records the legacy activity endpoint decomposes into, besides state_spans.
        "heart_rates",
        "step_counts",
        "sleep_sessions",
        "compression_low_suggestions",
        // Health records a test may write directly through the v4 endpoints.
        "lab_hba1c_results",
        "body_weights",
        // A Nightscout import records what it has run, which a second import reads.
        "migration_runs",
        "migration_sources",
    ];

    /// <summary>
    /// Teams and a person's own flag rules and views, which belong to no tenant and outlive one: a team one test
    /// makes would be in the next test's list of the same subject's teams.
    /// </summary>
    private static readonly string[] TeamTables =
        ["flag_rules", "people_views", "team_group_people", "team_group_staff", "team_groups", "team_site_declines", "team_site_staff", "team_tenant_access_roles", "team_tenant_access", "team_access_links", "team_invites", "team_members", "team_staff_invites", "teams"];

    /// <summary>The tables holding credentials, which the fixture restores its own into.</summary>
    private static readonly string[] CredentialTables =
    [
        "oauth_refresh_tokens",
        "oauth_authorization_codes",
        "oauth_device_codes",
        "oauth_grants",
        "oauth_clients",
        "auth_audit_log",
    ];

    private WebApplicationFactory<Nocturne.API.Program> CreateFactory(TestDatabase database, int port)
    {
        var factory = new ApiFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting($"ConnectionStrings:{ServiceNames.PostgreSql}", database.AppConnectionString);
            builder.UseSetting($"ConnectionStrings:{ServiceNames.PostgreSql}-migrator", database.MigratorConnectionString);
            builder.UseSetting($"{PostgreSqlConfiguration.SectionName}:{nameof(PostgreSqlConfiguration.MaxPoolSize)}", MaxPoolSize.ToString());
            builder.UseSetting("INSTANCE_KEY", InstanceKey);
            builder.UseSetting("BASE_DOMAIN", $"localhost:{port}");
            builder.UseSetting("DemoService:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IDemoModeService>(DemoModeService);
                services.AddSingleton<IAppPushSender>(PushSender);
                services.Replace(ServiceDescriptor.Singleton<IAccountLinkRoute>(sp =>
                {
                    LinkRoute.Delivery = sp.GetRequiredService<IAccountLinkDelivery>();
                    return LinkRoute;
                }));
                services.Replace(ServiceDescriptor.Scoped<IJwtService>(sp => new JwtService(
                    sp.GetRequiredService<IOptions<JwtOptions>>(),
                    sp.GetRequiredService<ILogger<JwtService>>(),
                    JwtClock)));
                ContextOpenLog.Register(services);
                BroadcastLog.Register(services);
                SecretEncryptionSwitch.Register(services);
                RemoveJobScheduler(services);
                RemoveSampleDataLiveFeed(services);
                RemoveConnectorRealtime(services);
                AlertEvaluations.Install(services);
            });
        });
        factory.UseKestrel(options => options.ListenLocalhost(port));
        return factory;
    }

    /// <summary>
    /// Takes <see cref="JobScheduler"/> out of a test host. A test that needs a job runs it itself.
    /// </summary>
    /// <remarks>
    /// The cleanup's TRUNCATE takes its locks one table at a time while the scheduler's alert sweep
    /// writes, and no order of the table list is safe from both of the sweep's orders. Its transition
    /// (<see cref="Nocturne.API.Services.Alerts.ExcursionTransitionWriter"/>) reads a rule, then its
    /// tracker state, then its timers and excursion: parent before child. Its lone insert of an alert
    /// instance or delivery locks the child, then the parent in the foreign key check.
    /// </remarks>
    internal static void RemoveJobScheduler(IServiceCollection services) =>
        services.Remove(services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(JobScheduler)));

    /// <summary>
    /// Takes <see cref="SampleDataLiveFeedService"/> out of a test host. Once a minute it writes the record tables for
    /// every seeded demo person, so its writes would race the cleanup's TRUNCATE as the scheduler's did
    /// (<see cref="RemoveJobScheduler"/>). No integration test needs it.
    /// </summary>
    internal static void RemoveSampleDataLiveFeed(IServiceCollection services) =>
        services.Remove(services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SampleDataLiveFeedService)));

    /// <summary>
    /// Takes <see cref="ConnectorRealtimeSupervisor"/> out of a test host. It connects to the source of every tenant
    /// whose connector is on, and its requests would count among those a write-back test records.
    /// </summary>
    internal static void RemoveConnectorRealtime(IServiceCollection services) =>
        services.Remove(services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(ConnectorRealtimeSupervisor)));

    /// <summary>
    /// Whether the host did not start because another process holds its port.
    /// </summary>
    /// <remarks>
    /// A port that is taken before Kestrel binds it gives an <see cref="AddressInUseException"/>. One taken between the
    /// bind and the listen gives the bare <see cref="SocketException"/>, one for each loopback address.
    /// </remarks>
    internal static bool IsPortTaken(IOException failure) =>
        failure.InnerException is { } inner
        && ((inner as AggregateException)?.InnerExceptions ?? [inner]).Any(ex =>
            ex is AddressInUseException or SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse });

    private protected virtual int NextPort() => FreeLoopbackPort();

    private protected static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
