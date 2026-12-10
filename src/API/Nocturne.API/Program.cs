using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Nocturne.API.Authorization;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Connectors.Tandem;
using Nocturne.API.Services.Demo;
using Nocturne.API.Services.DevOnly;
using Nocturne.API.Services.Docs;
using Nocturne.API.Services.Health.GoogleHealth;
using Nocturne.API.Services.Health.Oura;
using Nocturne.API.Services.Peers;
using Nocturne.API.Services.Seeding;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Audit;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Hubs;
using Nocturne.API.Reports;
using Nocturne.API.Middleware;
using Nocturne.API.Multitenancy;
using Nocturne.API.OpenApi;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Scalar.AspNetCore;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Cache.Extensions;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using FluentValidation;
using FluentValidation.AspNetCore;
using JwtOptions = Nocturne.Core.Models.Configuration.JwtOptions;

var operatorCommand = TandemCommands.IsInvoked(args);
var builder = WebApplication.CreateBuilder(operatorCommand ? [] : args);
if (operatorCommand)
    TandemCommands.QuietLogging(builder.Services);

// Try to find appsettings.json in solution root first, fallback to current directory
var configPath = Directory.GetCurrentDirectory();
var solutionRoot = Path.GetFullPath(Path.Combine(configPath, "..", "..", ".."));

if (File.Exists(Path.Combine(solutionRoot, "appsettings.json")))
{
    // Local development - use solution root
    builder.Environment.ContentRootPath = solutionRoot;
    configPath = solutionRoot;
}

// else: Docker or other deployment - use current directory (where files are copied)

builder.Configuration.SetBasePath(configPath);

// Config layering (later sources override earlier):
//   1. appsettings.example.json — committed defaults, safe to ship in container images.
//   2. appsettings.json — gitignored user overrides (optional; developers copy from example).
//   3. appsettings.{Environment}.json — environment-specific overrides.
//   4. Environment variables — runtime overrides (takes precedence over all files).
// Secrets should NEVER live in appsettings.json — use env vars or user-secrets.
builder.Configuration.AddJsonFile("appsettings.example.json", optional: true, reloadOnChange: true);
builder.Configuration.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true);
builder.Configuration.AddJsonFile(
    $"appsettings.{builder.Environment.EnvironmentName}.json",
    optional: true,
    reloadOnChange: true
);

// Ensure environment variables (injected by Aspire) take precedence over appsettings.json
builder.Configuration.AddEnvironmentVariables();

// Configure Kestrel to allow larger request bodies for analytics endpoints
// 90 days of demo data can exceed the 30MB default limit
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 100 * 1024 * 1024; // 100 MB
});

builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(ApplicationConstants.Shutdown.HostTimeoutSeconds));

builder.AddServiceDefaults();
builder.Services.AddRequestPathRedactor<CredentialPathRedactor>();

builder.Host.UseDefaultServiceProvider(options =>
{
    options.ValidateScopes = builder.Environment.IsDevelopment();
    options.ValidateOnBuild = builder.Environment.IsDevelopment();
});

// Configure PostgreSQL database
// Two connection strings: app role (nocturne-postgres) for runtime, migrator role
// (nocturne-postgres-migrator) for running migrations at startup. Both are required
// when migrations run; the migrator string is optional in NSwag/Testing mode.
var isTesting = builder.Environment.IsEnvironment("Testing");
var aspirePostgreSqlConnection = builder.Configuration.GetConnectionString(ServiceNames.PostgreSql)
    ?? (isTesting ? "" : throw new InvalidOperationException(
        $"ConnectionStrings:{ServiceNames.PostgreSql} is required."));
var migratorConnectionString = builder.Configuration.GetConnectionString($"{ServiceNames.PostgreSql}-migrator");

var postgreSqlOptions = PostgreSqlConfiguration.ResolveForEnvironment(
    aspirePostgreSqlConnection,
    builder.Configuration,
    builder.Environment.IsDevelopment());

builder.Services.AddPostgreSqlConfiguration(postgreSqlOptions);

if (!isTesting)
{
    builder.Services.AddPostgreSqlInfrastructure(postgreSqlOptions);
}
else
{
    // In Testing mode, skip NpgsqlDataSource creation (test factories provide their
    // own SQLite-backed IDbContextFactory) but still register repositories and shared
    // services so the DI container can resolve them for endpoint routing.
    builder.Services.AddDataServices();
}

builder.Services.AddDiscrepancyAnalysisRepository();
builder.Services.AddAlertRepositories();
builder.Services.AddV4Repositories();
builder.Services.AddHealthRepositories();
builder.Services.AddFoodRepositories();
builder.Services.AddNotificationAndEventRepositories();
builder.Services.AddAuditRepositories();

builder.Services.AddDataProtection()
    // Never change this string. It is part of the root purpose for every payload, and TOTP secrets
    // are persisted under it — changing it makes every stored secret permanently unreadable while
    // DataProtectionKeys still looks healthy. Left unset, it defaults to ContentRootPath, so a
    // changed container WORKDIR would do the same.
    .SetApplicationName("Nocturne")
    .PersistKeysToNocturneDb();

// Add compatibility proxy services
builder.Services.AddCompatibilityProxyServices(builder.Configuration);

// In-process, so entries are lost on restart.
builder.Services.AddNocturneMemoryCache();

// Add response caching for GET endpoints
builder.Services.AddResponseCaching();

builder.Services.AddRequestDecompression();

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IAuditContext, AuditContext>();
builder.Services.AddScheduledJob<AuditRetentionJob>();
builder.Services.AddScheduledJob<SoftDeleteCleanupJob>();
builder.Services.AddSingleton<GoogleHealthCoordinator>();
builder.Services.AddSingleton<IGoogleHealthGrantHolders, PostgresGoogleHealthGrantHolders>();
builder.Services.AddSingleton<IGoogleHealthSyncCoordinator>(provider =>
    provider.GetRequiredService<GoogleHealthCoordinator>());
builder.Services.AddScoped<GoogleHealthService>();
builder.Services.AddScoped<IGoogleHealthService>(provider => provider.GetRequiredService<GoogleHealthService>());
builder.Services.AddScoped<IConnectorDataPurge>(provider => provider.GetRequiredService<GoogleHealthService>());
builder.Services.AddGoogleHealthPlatform();
builder.Services.AddScoped<IGoogleHealthReadingWriter, GoogleHealthReadingWriter>();
builder.Services.AddHostedService<GoogleHealthWorker>();
builder.Services.AddScoped<OuraImportService>();
builder.Services.AddScoped<IConnectorDataPurge>(provider => provider.GetRequiredService<OuraImportService>());
builder.Services.AddSingleton<OuraImportJobService>();
builder.Services.AddScoped<IConnectorPurgeGuard, OuraImportPurgeGuard>();
builder.Services.AddDevOnlyGoogleHealthMock(builder.Environment, builder.Configuration);
builder.Services.AddDevOnlyEversenseMock(builder.Environment, builder.Configuration);

// Consumed by the dev-only admin controllers (Development) and the demo seed job the demo
// admin controller requests (demo container, all environments).
builder.Services.AddScoped<SampleDataSeeder>();
builder.Services.AddScoped<ISampleDataHistoryWriter, SampleDataHistoryWriter>();
builder.Services.AddScheduledJob<DemoSampleSeedJob>();
builder.Services.AddScoped<SampleDataLiveFeed>();
builder.Services.AddSingleton(SampleDataFeedScope.From(builder.Configuration));
builder.Services.AddHostedService<SampleDataLiveFeedService>();

builder.Services.AddSingleton<ReadAccessLogWriter>();
builder.Services.AddHostedService<ReadAccessLogDrain>();
builder.Services.AddScoped<ReadAccessAuditFilter>();
builder.Services.AddControllers(options =>
{
    options.Filters.Add<NightscoutJsonFilter>();
    options.Filters.Add<ScheduleConventionFilter>();
    options.Filters.Add<TenantCacheVaryFilter>();
    options.Filters.Add<RecreationBlockedFilter>();
    options.Filters.Add<RemoteAccountAccessFilter>();
    options.Filters.AddService<ReadAccessAuditFilter>();
    options.AddNocturneBindingConventions();
})
.ConfigureApplicationPartManager(manager =>
    AuthorizationConfiguration.ConfigureControllerDiscovery(
        manager, DevOnlyEndpoints.AreEnabled(builder.Environment, builder.Configuration)));
builder.Services.AddTransient<
    Microsoft.Extensions.Options.IConfigureOptions<Microsoft.AspNetCore.Mvc.MvcOptions>,
    NightscoutJsonInputFormatterSetup>();
builder.Services.AddFluentValidationAutoValidation();
builder.Services.AddValidatorsFromAssemblyContaining<Program>();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiErrorEnvelopeHandler>();
builder.Services.AddEndpointsApiExplorer();

// ── OpenAPI document generation ──────────────────────────────────────
// Microsoft OpenAPI serves specs at RUNTIME for Scalar interactive docs. The build-time NSwag
// spec that feeds TypeScript and SDK codegen is configured in NSwagDocumentConfiguration, which
// the application host never reaches — NSwag boots the app through NSwagStartup.

builder.Services.AddOpenApi("nocturne", options =>
{
    options.ShouldInclude = ApiDocumentMembership.InNocturneDocument;
    options.AddOperationTransformer<SummaryToDescriptionOperationTransformer>();
    options.AddOperationTransformer<RequiredQueryParameterOperationTransformer>();
    options.AddOperationTransformer<ControllerTagOperationTransformer>();
    options.AddOperationTransformer<SecurityRequirementOperationTransformer>();
    options.AddSchemaTransformer<NumericSchemaTransformer>();
    options.AddDocumentTransformer<TagDescriptionDocumentTransformer>();
    options.AddDocumentTransformer<SecuritySchemeDocumentTransformer>();
    options.AddDocumentTransformer<IntroductionDocumentTransformer>();
    options.AddDocumentTransformer<ScalarExtensionsDocumentTransformer>();
});

builder.Services.AddOpenApi("nightscout", options =>
{
    options.ShouldInclude = ApiDocumentMembership.InNightscoutDocument;
    options.AddOperationTransformer<SummaryToDescriptionOperationTransformer>();
    options.AddOperationTransformer<RequiredQueryParameterOperationTransformer>();
    options.AddOperationTransformer<ControllerTagOperationTransformer>();
    options.AddOperationTransformer<SecurityRequirementOperationTransformer>();
    options.AddSchemaTransformer<NumericSchemaTransformer>();
    options.AddDocumentTransformer<TagDescriptionDocumentTransformer>();
    options.AddDocumentTransformer<SecuritySchemeDocumentTransformer>();
    options.AddDocumentTransformer<IntroductionDocumentTransformer>();
    options.AddDocumentTransformer<ScalarExtensionsDocumentTransformer>();
});

// ── Service registration (grouped by concern) ──────────────────────────
builder.Services.AddApiCoreServices(builder.Configuration);
builder.Services.AddAuthenticationAndIdentity(builder.Configuration);
builder.Services.AddDomainServices();
builder.Services.AddV4Infrastructure();
builder.Services.AddRealTimeAndNotifications(builder.Configuration);
builder.Services.AddAlertingAndMonitoring(builder.Configuration);
builder.Services.AddConnectorInfrastructure(builder.Configuration);
builder.Services.AddMigrationServices();
builder.Services.AddCustomReports();
builder.Services.AddPeers(builder.Configuration);


// Configure JWT authentication - derive signing key from instance key
var secretKey = isTesting
    ? InstanceKeyDigest.ResolveKey(builder.Configuration) is { Length: > 0 } configuredKey
        ? configuredKey
        : "test-instance-key-for-unit-tests-minimum-length"
    : InstanceKeyDigest.RequireKey(builder.Configuration);
var key = Encoding.UTF8.GetBytes(secretKey);
builder.Services.AddSingleton<IAuditEntityIdKey>(new AuditEntityIdKey(key));

builder
    .Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.RequireHttpsMetadata = false;
        options.SaveToken = true;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(key),
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
        };
    });

builder.Services.AddNocturneAuthorization();

// Configure CORS for frontend with credentials support.
// AllowAnyOrigin() cannot be combined with AllowCredentials() per the CORS spec, and a
// static allow-list can't cover the open-ended per-tenant wildcard subdomains
// ({slug}.{BaseDomain}) or public shares ({token}.share.{BaseDomain}). Instead validate the
// origin against the configured base domain: apex + any subdomain are allowed, loopback
// origins only in development. See CorsOriginPolicy.
// Normalize the configured base domain once (strip scheme/path/port/stray dots) so
// misformatted values like "https://nocturne.run" or "nocturne.run/" still resolve to
// a matchable host instead of silently disabling cross-origin CORS. See CorsOriginPolicy.
const string PublicDocsCorsPolicy = "PublicDocs";
var rawCorsBaseDomain = builder.Configuration[BaseDomainOptions.ConfigKey] ?? "";
var corsBaseDomain = CorsOriginPolicy.NormalizeBaseHost(rawCorsBaseDomain);
var corsAllowLocalhost = builder.Environment.IsDevelopment();
// A credentialed CORS base must be a real multi-label domain; a bare suffix ("com") or
// single-label/empty value would either widen the allow-list or disable it. The predicate
// already fails closed on such values — validity is surfaced at startup below.
var corsBaseDomainIsValid = corsBaseDomain.Length > 0 && corsBaseDomain.Contains('.');
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy
            .SetIsOriginAllowed(origin => CorsOriginPolicy.IsAllowed(origin, corsBaseDomain, corsAllowLocalhost))
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials(); // Required for cookies/auth to work cross-origin
    });

    // The OpenAPI specs and Scalar assets are tenantless, unauthenticated, and already
    // readable by anyone, so they're served to any origin — this is what lets docs sites
    // hosted off the base domain (getnocturne.dev) embed the reference. Kept as a separate
    // policy because the default one allows credentials, which the CORS spec forbids
    // combining with AllowAnyOrigin. No credentials here, so no tenant data is reachable.
    options.AddPolicy(PublicDocsCorsPolicy, policy =>
    {
        policy
            .AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader();
    });

    options.AddPolicy(LegacyApiCorsPolicy.Name, LegacyApiCorsPolicy.Configure);
});
builder.Services.AddOptions<CorsOptions>().Configure<IConfiguration>((options, configuration) =>
    options.AddPolicy(DocsSiteCorsPolicy.Name, policy =>
        DocsSiteCorsPolicy.Configure(policy, DocsSiteCorsPolicy.Origins(configuration))));

var app = builder.Build();

if (operatorCommand)
{
    Environment.ExitCode = await TandemCommands.RunAsync(
        app.Services, args, Console.Out, CancellationToken.None);
    return;
}

var docsSiteOrigins = DocsSiteCorsPolicy.Origins(app.Configuration);

var loopApnsKeyId = app.Services.GetRequiredService<IOptions<LoopConfiguration>>().Value.ApnsKeyId;
app.Logger.LogInformation(
    "Loop configuration loaded - APNS Key ID: {LoopApnsKeyId}",
    string.IsNullOrEmpty(loopApnsKeyId) ? "Not configured" : $"{loopApnsKeyId[..Math.Min(4, loopApnsKeyId.Length)]}****");

// Surface the effective credentialed-CORS base domain so operators can see what's active.
// An invalid base (bare suffix, single-label, or empty) fails closed: cross-origin CORS is
// disabled and only same-origin (plus loopback in Development) requests are admitted.
if (corsBaseDomainIsValid)
{
    app.Logger.LogInformation("CORS base domain: {CorsBaseDomain}", corsBaseDomain);
}
else if (app.Environment.IsDevelopment())
{
    app.Logger.LogInformation(
        "CORS base domain '{RawCorsBaseDomain}' is not a multi-label host; cross-origin CORS is "
        + "disabled (loopback origins are still allowed in Development).",
        rawCorsBaseDomain);
}
// The key decides more than CORS, and the rest cannot fail closed the way CORS does: the
// WebAuthn relying-party id is fixed at startup, and a browser reports the refusal it causes as
// an opaque security error naming nothing an operator can search for. Split by cause so each
// names the rp.id the deployment actually ended up with.
else if (string.IsNullOrWhiteSpace(rawCorsBaseDomain))
{
    app.Logger.LogError(
        "{ConfigKey} is unset or blank. Cross-origin CORS is disabled (fail closed), passkeys "
        + "are bound to 'localhost' so browsers will refuse to create or use one on any other "
        + "address, and OIDC sign-in has no redirect URI to send. Set it to the address people "
        + "browse to and restart.",
        BaseDomainOptions.ConfigKey);
}
else
{
    app.Logger.LogError(
        "CORS base domain '{RawCorsBaseDomain}' is not a valid multi-label host ({ConfigKey}). "
        + "Cross-origin CORS is disabled (fail closed) — tenant and share subdomains will be "
        + "rejected until this is corrected, and passkeys are bound to a relying-party id derived "
        + "from the same value, so browsers will refuse them too.",
        rawCorsBaseDomain, BaseDomainOptions.ConfigKey);
}

// Configure middleware pipeline
app.UseSecurityHeaders();
// A request Kestrel refuses while the action reads it (a body over [RequestSizeLimit]) keeps its
// own status, 413 say, rather than reading as a server failure.
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = exception => exception is BadHttpRequestException refused
        ? refused.StatusCode
        : StatusCodes.Status500InternalServerError,
});
app.UseStatusCodePages();
// Documentation paths get the any-origin policy, foreign origins on the legacy API get
// LegacyApiCorsPolicy when the instance enables cors, everything else the credentialed default.
// A listed documentation site is decided after tenant resolution instead; see DocsSiteCorsPolicy.
// The branches are complementary so exactly one CORS middleware ever runs per request:
// chaining two would emit conflicting Access-Control-Allow-Origin headers. All sit ahead of
// UseStaticFiles so the Scalar assets under wwwroot/scalar are covered, and ahead of
// UseRouting so preflights short-circuit.
bool FromDocsSite(HttpContext context) =>
    !PublicDocsMiddleware.IsPublicDocsPath(context)
    && DocsSiteCorsPolicy.IsListedOrigin(context, docsSiteOrigins, corsBaseDomain, corsAllowLocalhost);
bool UsesLegacyApiCors(HttpContext context) =>
    LegacyApiCorsPolicy.Applies(context, app.Configuration, corsBaseDomain, corsAllowLocalhost);
app.UseWhen(PublicDocsMiddleware.IsPublicDocsPath, branch => branch.UseCors(PublicDocsCorsPolicy));
app.UseWhen(
    context => !FromDocsSite(context) && !PublicDocsMiddleware.IsPublicDocsPath(context) && UsesLegacyApiCors(context),
    branch => branch.UseCors(LegacyApiCorsPolicy.Name));
app.UseWhen(
    context => !FromDocsSite(context) && !PublicDocsMiddleware.IsPublicDocsPath(context) && !UsesLegacyApiCors(context),
    branch => branch.UseCors());
app.UseNocturneForwardedHeaders(builder.Configuration);
app.UseMiddleware<ClientAddressMiddleware>();
// After the forwarded headers, so the host tested is the caller's rather than the gateway's. The
// public year-in-review host serves no file: its requests reach tenant resolution's 404.
var baseDomainOptions = app.Services.GetRequiredService<IOptions<BaseDomainOptions>>().Value;
app.UseWhen(
    context => !baseDomainOptions.IsWrappedHost(context.Request.Host),
    branch => branch.UseStaticFiles());

// Response caching must run after UseForwardedHeaders so its cache key uses the per-tenant
// Host (rewritten from X-Forwarded-Host) rather than the constant gateway destination host
// (the gateway suppresses the original Host). Paired with TenantCacheVaryFilter (Vary: Cookie),
// this keeps tenant-scoped responses isolated per tenant and per credential in the shared cache.
// The public year-in-review images are cached at the edge only: a delete must stop them here at once, and they would
// fill the cache that tenant reads share (WrappedPublicController).
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments(
        TenantResolutionMiddleware.WrappedPublicPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase),
    branch => branch.UseResponseCaching());

app.UseMiddleware<JsonExtensionMiddleware>();
app.UseMiddleware<V2FallbackMiddleware>();
app.UseMiddleware<LegacyCountMiddleware>();

// Here rather than where minimal hosting would insert it, so the middleware below see the
// matched endpoint.
app.UseRouting();
app.UseRequestDecompression();

// The policies are attached to endpoints, so this needs UseRouting to have run. Everything
// without a policy passes through untouched, and no policy partitions on anything this position
// withholds: all but one partition on pre-auth request data (the remote address or the Host),
// and translation-drafts partitions on the raw credential because HttpContext.Items["AuthContext"]
// is not populated until AuthenticationMiddleware, further down.
app.UseRateLimiter();

app.UseMiddleware<PublicDocsMiddleware>();
app.UseMiddleware<ApexCallbackRelayMiddleware>();
app.UseMiddleware<TenantResolutionMiddleware>();
app.UseWhen(
    context => FromDocsSite(context) && DocsSiteCorsPolicy.AdmitsTenant(context),
    branch => branch.UseCors(DocsSiteCorsPolicy.Name));
app.UseWhen(
    context => FromDocsSite(context) && !DocsSiteCorsPolicy.AdmitsTenant(context) && UsesLegacyApiCors(context),
    branch => branch.UseCors(LegacyApiCorsPolicy.Name));
app.UseWhen(
    context => FromDocsSite(context) && !DocsSiteCorsPolicy.AdmitsTenant(context) && !UsesLegacyApiCors(context),
    branch => branch.UseCors());
app.UseMiddleware<TenantSetupMiddleware>();
app.UseMiddleware<AuthenticationMiddleware>();
app.UseMiddleware<MemberScopeMiddleware>();
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/hubs"),
    hubs => hubs.UseMiddleware<ReaderRecordingMiddleware>());
app.UseMiddleware<AuditContextMiddleware>();

// There is no app.UseAuthentication() call here, and adding one would be a security regression.
//
// The framework's authentication middleware is NOT absent — minimal hosting auto-inserts it at the
// HEAD of the pipeline because AddAuthentication is registered, and an explicit app.UseAuthentication()
// is what suppresses that auto-add. So calling it here would move the JwtBearer scheme from before
// AuthenticationMiddleware to after it, letting the scheme's principal overwrite whatever the handler
// chain decided. That scheme validates strictly less — no issuer or audience check, no tenant pin, no
// revocation check — while trusting the same signing key, so it would re-admit exactly the tokens the
// chain rejects and undo the rejection in SetUnauthenticated.
//
// Running ahead of the chain is harmless only because AuthenticationMiddleware assigns
// context.User on every path, success and rejection alike, so it always owns the final principal.
// That invariant is what makes this safe; do not weaken it.
//
// The scheme also gives UseAuthorization a challenge scheme, so an anonymous request gets 401
// rather than 500. No policy names an authentication scheme, so PolicyEvaluator reads context.User
// directly.
app.UseAuthorization();

app.UseMiddleware<CompatibilityProxyMiddleware>();

// Map native API controllers
app.MapControllers();

// Map SignalR hubs for real-time communication
app.MapHub<DataHub>("/hubs/data");
app.MapHub<AlarmHub>("/hubs/alarms");
app.MapHub<AlertHub>("/hubs/alerts");
app.MapHub<ConfigHub>("/hubs/config");
app.MapHub<HomeAssistantHub>("/hubs/home-assistant");
app.MapHub<OverviewHub>("/hubs/overview");

// Serve OpenAPI specs at /openapi/{documentName}.json
app.MapOpenApi().RequireRateLimiting(ServiceRegistrationExtensions.DocsRateLimitPolicy);

var scalarCss = NocturneScalarTheme.Build();

// Scalar interactive API docs at /scalar/{documentName}
app.MapScalarApiReference((options, httpContext) =>
{
    options.WithTheme(ScalarTheme.Mars);
    options.WithOpenApiRoutePattern("/openapi/{documentName}.json");
    options.WithOperationTitleSource(OperationTitleSource.Path);
    options.AddDocument("nocturne", "Nocturne API", isDefault: true);
    options.AddDocument("nightscout", "Nightscout API");
    // Built from src/Web/packages/scalar-plugin; renders the diagrams and the other fenced blocks
    // of the reference pages.
    // A path: this page loads Scalar from its own host, so the import resolves against the page and
    // does not depend on the forwarded scheme or host.
    options.AddPluginUrl("/scalar/nocturne-plugin.js");
    if (!string.IsNullOrEmpty(scalarCss))
        options.WithCustomCss(scalarCss);
    options.EnablePersistentAuthentication();

    // Resolved per request by ScalarAuthProvider; absent when the host resolves to no
    // tenant (a bare instance, or a share host), in which case the reference still
    // renders and only "Send request" is unusable.
    var scalarAuth = httpContext.Items[ScalarAuthContext.HttpContextItemKey] as ScalarAuthContext;
    var demoToken = scalarAuth?.BearerToken is { Length: > 0 } token ? token : null;

    // Scalar selects every listed scheme that a document defines, all at once, and an
    // unauthorized oauth2 then sends an empty "Authorization: Bearer" over any bearer token.
    // So the list names exactly one scheme per document: apiSecret is the Nightscout
    // document's, the other the Nocturne document's. AddPreferredSecuritySchemes appends to
    // the list rather than replacing it.
    options
        .AddPreferredSecuritySchemes(
            demoToken is null ? SecuritySchemeDefinitions.OAuth2 : SecuritySchemeDefinitions.Bearer,
            SecuritySchemeDefinitions.ApiSecret)
        .AddAuthorizationCodeFlow(SecuritySchemeDefinitions.OAuth2, flow =>
        {
            // The client is registered per tenant against this exact redirect URI;
            // authorize-time matching is byte-exact. Left unset when no tenant resolved,
            // so the flow is visibly unconfigured rather than pointing somewhere wrong.
            if (scalarAuth is not null)
            {
                flow.ClientId = scalarAuth.ClientId;
                flow.RedirectUri = scalarAuth.RedirectUri;

                // The spec's endpoints are relative, and Scalar passes them to `new URL()`
                // with no base, which throws ("Failed to authorize oauth2 flow").
                var origin = new Uri(scalarAuth.RedirectUri).GetLeftPart(UriPartial.Authority);
                flow.AuthorizationUrl = origin + SecuritySchemeDefinitions.AuthorizationUrl;
                flow.TokenUrl = origin + SecuritySchemeDefinitions.TokenUrl;
            }
            flow.Pkce = Pkce.Sha256;
            flow.SelectedScopes = [Scope.FullAccess];
        })
        .AddApiKeyAuthentication(SecuritySchemeDefinitions.ApiSecret, apiKey =>
        {
            apiKey.Value = string.Empty;
        });

    // On a demo tenant, hand Scalar a token for the shared demo member so requests work
    // with no sign-in step. Never populated for a real tenant.
    if (demoToken is not null)
        options.AddHttpAuthentication(SecuritySchemeDefinitions.Bearer, bearer => bearer.Token = demoToken);
}).RequireRateLimiting(ServiceRegistrationExtensions.DocsRateLimitPolicy);

// Add root endpoint to serve a basic info page. The payload includes the tenant's latest
// entry (sgv/mbg/direction), and on an ordinary tenant host the share RLS does not restrict
// the read (app.is_share is not 'true'), so the endpoint gate is the only protection for that
// PHI. No AllowAnonymous: the HasPermissions fallback policy applies, as on the rest of the
// API surface. A public info page would need the latest_entry payload stripped first.
app.MapGet(
    "/",
    async (IEntryService entries) =>
    {
        // The latest entry may be a cache hit; database_status says whether one was served, not that the database was reached.
        string databaseStatus = "unknown";
        object? latestEntry = null;

        try
        {
            var entry = await entries.GetCurrentEntryAsync();

            if (entry != null)
            {
                databaseStatus = "connected";
                latestEntry = new
                {
                    date = entry.Date,
                    dateString = entry.DateString,
                    sgv = entry.Sgv,
                    mbg = entry.Mbg,
                    direction = entry.Direction,
                };
            }
            else
            {
                databaseStatus = "connected_no_data";
            }
        }
        catch (Exception)
        {
            databaseStatus = "disconnected";
        }

        return Results.Json(
            new
            {
                name = "Nocturne API",
                version = AppVersion.Current,
                description = "Modern C# rewrite of Nightscout API",
                api_documentation = "/openapi/v1.json",
                aspire_dashboard_note = "API documentation is available via Scalar in the Aspire dashboard",
                database_status = databaseStatus,
                latest_entry = latestEntry,
                endpoints = new
                {
                    status = "/api/v1/status",
                    entries = "/api/v1/entries",
                    treatments = "/api/v1/treatments",
                    profile = "/api/v1/profile",
                    versions = "/api/versions",
                },
            }
        );
    }
);

app.MapDefaultEndpoints();

app.Services.GetRequiredService<CredentialPathRedactor>()
    .Load(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints));

// Skip database migrations when running in NSwag/OpenAPI generation mode
// NSwag launches the app to extract the OpenAPI schema, but we don't need DB access for that
var isNSwagGeneration = IsRunningInNSwagContext();

if (!isNSwagGeneration)
    app.Services.GetRequiredService<Nocturne.API.Services.Alerts.Engines.AlertEngineNativeLibrary>();
if (!isNSwagGeneration && !app.Environment.IsEnvironment("Testing"))
{
    // Validate that the migrator connection string is present and uses a different role.
    if (string.IsNullOrWhiteSpace(migratorConnectionString))
    {
        throw new InvalidOperationException(
            $"ConnectionStrings:{ServiceNames.PostgreSql}-migrator is required. " +
            "See docs/postgres/bootstrap-roles.sql.");
    }

    DatabaseInitializationExtensions.ValidateRoleSeparation(aspirePostgreSqlConnection, migratorConnectionString);

    // Run migrations under the dedicated migrator role using a throwaway data source.
    {
        using var scope = app.Services.CreateScope();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
        var interceptor = scope.ServiceProvider.GetRequiredService<TenantConnectionInterceptor>();
        await DatabaseInitializationExtensions.RunMigrationsAsync(migratorConnectionString, logger, interceptor);

        // Apply the per-category public-share RLS policies, derived from the C# category map,
        // so they cannot drift from the code. Runs under the migrator role like migrations.
        await DatabaseInitializationExtensions.ReconcileShareRlsPoliciesAsync(migratorConnectionString, logger);

        // Apply the tenant-table storage parameters; see TenantTableStorageParameters for why.
        await DatabaseInitializationExtensions.ReconcileTenantTableStorageParametersAsync(migratorConnectionString, logger);

        var startedAt = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var grantRevocation = scope.ServiceProvider.GetRequiredService<GrantRevocationService>();
        await DatabaseInitializationExtensions.ReconcileMembershipReasonsAsync(
            migratorConnectionString,
            startedAt,
            (unit, changes, token) => TeamReasonWrites.ApplyAsync(unit, changes, grantRevocation, startedAt, token),
            logger);

        // Background job records left Pending/Running by a previous process are orphans —
        // the detached tasks died with it. Mark them Interrupted so polls report the truth.
        await DatabaseInitializationExtensions.MarkInterruptedJobsAsync(
            migratorConnectionString, Nocturne.API.Services.BackgroundJobLiveStates.ByTable, logger);
    }

    // Validate RLS, ownership, default privileges, and the context pool's isolation under the app role.
    await app.Services.ValidateDatabaseConfigurationAsync();

    // Sync config-managed OIDC providers to the database (satisfies FK constraints)
    await OidcProviderService.SyncConfigProvidersAsync(app.Services);

    // Bring pre-existing credential columns onto their at-rest storage format. Runs after
    // migrations (it depends on the widened share_token column) and before the server accepts
    // requests, so no request can read a column in the old format.
    await CredentialAtRestStartupTask.RunAsync(app.Services);

    await Nocturne.API.Services.Alerts.ConditionSchemaMigration.RunAsync(app.Services);

    app.Lifetime.ApplicationStarted.Register(() => _ = app.Services
        .GetRequiredService<Nocturne.API.Services.V4.RawMmolProfileNotifier>()
        .NotifyAllAsync(app.Lifetime.ApplicationStopping));
}
else if (isNSwagGeneration)
{
    Console.WriteLine("[NSwag] Skipping database migrations - running in OpenAPI generation mode");
}

// Bootstrap platform admin on startup
if (!isNSwagGeneration && !app.Environment.IsEnvironment("Testing"))
{
    using (var scope = app.Services.CreateScope())
    {
        var bootstrap = scope.ServiceProvider.GetRequiredService<PlatformAdminBootstrapService>();
        await bootstrap.BootstrapAsync(CancellationToken.None);
    }
}

if (!app.Environment.IsDevelopment() && DevOnlyEndpoints.IsOptedIn(app.Configuration))
{
    app.Logger.LogWarning(
        "{Variable} is set: the unauthenticated dev-only endpoints (api/v4/dev-only) are enabled in "
        + "the {Environment} environment. This is for the end-to-end test stack only; never set it "
        + "on a real deployment.",
        DevOnlyEndpoints.EnableVariable, app.Environment.EnvironmentName);
}

// Development only: re-seed the committed dev identity fixture (real WebAuthn
// public keys) so a database wipe doesn't cost developers their passkey login.
if (app.Environment.IsDevelopment() && !isNSwagGeneration)
{
    using var devSeedScope = app.Services.CreateScope();
    var devSeedLogger = devSeedScope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    await DevIdentityFixtureSeeder.SeedAsync(
        devSeedScope.ServiceProvider.GetRequiredService<Nocturne.Core.Contracts.Auth.ISubjectRepository>(),
        devSeedScope.ServiceProvider.GetRequiredService<Nocturne.Core.Contracts.Auth.IPasskeyCredentialRepository>(),
        app.Configuration, app.Services.GetRequiredService<TimeProvider>(), devSeedLogger, CancellationToken.None);
}

await app.RunAsync();

// Detects if the application is being run by NSwag for OpenAPI document generation.
// NSwag uses its AspNetCore.Launcher to load and introspect the app without actually running it.
static bool IsRunningInNSwagContext()
{
    // Check if the entry assembly is the NSwag launcher
    var entryAssembly = System.Reflection.Assembly.GetEntryAssembly();
    if (
        entryAssembly?.GetName().Name?.Contains("NSwag", StringComparison.OrdinalIgnoreCase) == true
    )
    {
        return true;
    }

    // Check command line for NSwag invocation (covers dotnet exec scenarios)
    var commandLine = Environment.CommandLine;
    if (
        commandLine.Contains("NSwag", StringComparison.OrdinalIgnoreCase)
        || commandLine.Contains("nswag", StringComparison.OrdinalIgnoreCase)
    )
    {
        return true;
    }

    return false;
}

// Make Program accessible for testing
namespace Nocturne.API
{
    public partial class Program { }
}

// NSwag 14.x discovers the host via reflection on the entry-point type's DeclaringType.
// .NET 10.0.104 compiles top-level statements into a global "Program" class (not Nocturne.API.Program),
// so this partial must be in the global namespace for NSwag to find CreateHostBuilder.
public partial class Program
{
    public static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .ConfigureWebHostDefaults(webBuilder =>
            {
                webBuilder.UseStartup<NSwagStartup>();
            });
}

/// <summary>Minimal startup used only by NSwag for OpenAPI schema extraction.</summary>
internal class NSwagStartup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddControllers(options => options.AddNocturneBindingConventions())
            .AddApplicationPart(typeof(Nocturne.API.Program).Assembly);

        services.AddOpenApiDocument(NSwagDocumentConfiguration.Configure);
    }

    public void Configure(IApplicationBuilder app)
    {
        app.UseRouting();
    }
}
