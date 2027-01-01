using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Fido2NetLib;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.API.Authorization;
using Nocturne.API.Configuration;
using Nocturne.API.Services;
using Nocturne.API.Middleware;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Multitenancy;
using Nocturne.API.RateLimiting;
using Nocturne.API.Services.AidDetection;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.AppPush;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Auth.RefusedKeys;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.BolusWizard;
using Nocturne.API.Services.CoachMarks;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Services.SetupHub.Items;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Content;
using Nocturne.Core.Contracts.Translations;
using Nocturne.API.Services.Timezones;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Services.ChartData.Stages;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Connectors.Glooko;
using Nocturne.API.Services.Connectors.Tandem;
using Nocturne.API.Services.Demo;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.API.Services.Docs;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Sleep;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.NotificationActionHandlers;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Notifications.External;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Telemetry;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Services.WriteBack;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Nightscout;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.CoachMarks;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Infrastructure.Shared.Services;
using JwtOptions = Nocturne.Core.Models.Configuration.JwtOptions;
using OidcOptions = Nocturne.Core.Models.Configuration.OidcOptions;
using OpenTelemetry.Metrics;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Foods;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.API.Services.Platform.Releases;

namespace Nocturne.API.Extensions;

/// <summary>
/// Extension methods that organize DI registrations into logical groups,
/// keeping Program.cs scannable.
/// </summary>
public static class ServiceRegistrationExtensions
{
    /// <summary>
    /// Rate-limiting policy for the token endpoint, but for the refresh requests that <see cref="RefreshRequestLimiter"/>
    /// counts, and for introspection.
    /// </summary>
    public const string OAuthTokenRateLimitPolicy = "oauth-token";

    /// <summary>
    /// Rate-limiting policy for the documentation endpoints, which are mapped rather than
    /// controller actions and so cannot carry the attribute.
    /// </summary>
    public const string DocsRateLimitPolicy = "docs";

    /// <summary>
    /// Rate-limiting policy for connector credential verification, which is named here rather than
    /// inline so the action's attribute and the registration read the same value.
    /// </summary>
    public const string ConnectorVerifyRateLimitPolicy = "connector-verify";

    /// <summary>
    /// Rate-limiting policy for the page-view beacon, named here so the action's attribute and the
    /// registration read the same value.
    /// </summary>
    public const string PageViewRateLimitPolicy = "page-view";

    /// <summary>
    /// Rate-limiting policy for the public year-in-review endpoints, named here so the controller's attribute and
    /// the registration read the same value.
    /// </summary>
    public const string WrappedPublicRateLimitPolicy = "wrapped-public";

    /// <summary>
    /// The rate-limiting policies that count requests in a fixed window, each with its partition key,
    /// ceiling and window. A policy that bounds the calling client resolves its partition through
    /// <see cref="ClientRateLimitKey"/>, whose address is the one <see cref="ClientAddressResolver"/>
    /// settles.
    /// </summary>
    internal static readonly (string Policy, Func<HttpContext, string> PartitionKey, int PermitLimit, TimeSpan Window)[] FixedWindowPolicies =
    [
        (OAuthTokenRateLimitPolicy, ClientRateLimitKey.Resolve, 30, TimeSpan.FromMinutes(1)),
        ("oauth-device", ClientRateLimitKey.Resolve, 10, TimeSpan.FromMinutes(1)),
        // RFC 7591 Dynamic Client Registration.
        ("oauth-register", ClientRateLimitKey.Resolve, 10, TimeSpan.FromHours(1)),
        ("oauth-device-approve", ClientRateLimitKey.Resolve, 20, TimeSpan.FromMinutes(1)),
        ("totp-login", ClientRateLimitKey.Resolve, 10, TimeSpan.FromMinutes(1)),
        // The passkey ceremonies. An assertion is phishing-resistant and its challenge is a
        // stateless Data Protection token, so what these bound is the work each attempt costs —
        // the credential lookup, the audit row a failure writes, and the crypto the completion
        // step runs. Two things set the ceilings well above that work: a ceremony spends two
        // permits (options then complete), and a household or clinic behind one NAT or on one IPv6
        // network is a single partition, so the whole family signs in from one bucket.
        ("passkey-login", ClientRateLimitKey.Resolve, 30, TimeSpan.FromMinutes(1)),
        // Also bounds the other ways to enrol a sign-in factor or redeem a creation link. An
        // authenticator spends one permit for each code tried at setup, and each refusal writes an
        // audit row.
        ("passkey-register", ClientRateLimitKey.Resolve, 20, TimeSpan.FromMinutes(1)),
        // A recovery code is a one-time human-typed secret and the last way back into an account,
        // so the ceiling has to leave room to mistype ten characters under stress. The window,
        // not the ceiling, is what makes this an order of magnitude tighter than totp-login: an
        // authenticator code rotates every 30 seconds, a recovery code does not.
        ("passkey-recovery", ClientRateLimitKey.Resolve, 10, TimeSpan.FromMinutes(10)),
        // The one anonymous ceremony that writes a row before any credential exists: each start
        // files a pending subject under a display name not already taken, and nothing else prunes
        // them.
        ("passkey-access-request", ClientRateLimitKey.Resolve, 5, TimeSpan.FromMinutes(10)),
        // First-run setup: creating the tenant, the owner ceremonies (options then complete, so two
        // permits each) and the OIDC callback that exchanges a code with the provider. Only
        // reachable while no member of the instance holds a credential, so the ceiling covers one
        // operator retrying a ceremony rather than a population signing in.
        ("setup", ClientRateLimitKey.Resolve, 20, TimeSpan.FromMinutes(1)),
        // The "is this name free?" probes — owner username and tenant slug — which a form issues
        // per keystroke behind a 400ms debounce, so a hunt-and-peck typist spends a permit per
        // character. Sized for a full name typed that way plus a retry; past that the frontend
        // carries it, treating a probe it could not complete as unverified rather than refused.
        // The ceiling bounds what each anonymous request costs: a membership or tenant lookup,
        // and for the username the operator's optional validation webhook.
        ("name-availability", ClientRateLimitKey.Resolve, 60, TimeSpan.FromMinutes(1)),
        // The anonymous invite lookups, member and alert. Their tokens are long random strings, so
        // grinding one is infeasible at any rate; what the ceiling bounds is the database query
        // each anonymous request costs. An invite page reads once per visit, which leaves the
        // ceiling room for reloads and for a clinic behind one NAT or on one IPv6 network.
        ("invite-lookup", ClientRateLimitKey.Resolve, 30, TimeSpan.FromMinutes(1)),
        // One address. GuestActivationLimiter bounds every address at one tenant together.
        ("guest-activate", ClientRateLimitKey.Resolve, 5, TimeSpan.FromMinutes(10)),
        // Redeeming a login code. The code is a random string of refresh-token length, so grinding
        // one is infeasible at any rate; the ceiling bounds what an anonymous attempt costs, which
        // is one indexed lookup and the audit row a refusal writes. A browser handed a code spends
        // one permit, and every code its holder could legitimately present was minted in the last
        // five minutes.
        ("login-handoff", ClientRateLimitKey.Resolve, 10, TimeSpan.FromMinutes(1)),
        // Asking for a recovery link sends mail to someone else's inbox when the address is theirs.
        // The ceiling bounds one client; LoginCodeService.MayEmailAsync bounds what reaches one
        // account from every client together.
        ("recovery-link", ClientRateLimitKey.Resolve, 5, TimeSpan.FromMinutes(10)),
        // A signed-in member asking for their own confirmation link again. Each one is mail, so the
        // ceiling is as tight as a recovery link's.
        ("email-confirmation", ClientRateLimitKey.Resolve, 5, TimeSpan.FromMinutes(10)),
        // Setting a recovery email sends a confirmation link to the address given, which may not
        // be the member's own, so each write is mail to a stranger's inbox as well.
        ("recovery-email", ClientRateLimitKey.Resolve, 5, TimeSpan.FromMinutes(10)),
        // Friction against naive abuse only — this does NOT bound the refresh_tokens table. The
        // real ceiling is DemoSessionLimits.MaxLiveSessions, enforced on the subject id.
        ("demo-session", ClientRateLimitKey.Resolve, 10, TimeSpan.FromMinutes(5)),
        ("support-issues", ClientRateLimitKey.Resolve, 5, TimeSpan.FromHours(1)),
        // The public year-in-review pages and images, which anyone with a link fetches, crawlers included. A miss
        // is not cached, so this bounds the route lookups an address can cost; 80 bits of token make a sweep useless.
        (WrappedPublicRateLimitPolicy, ClientRateLimitKey.Resolve, 300, TimeSpan.FromMinutes(1)),
        // Each contribution opens an upstream PR, directly or through the relay, so the ceiling
        // bounds how much of that a caller can spend. The page is server-rendered, so the address
        // only distinguishes contributors when it comes off the signed header. One bucket for
        // every contribution flow: what is bounded is pull requests upstream, not endpoints.
        (ContributionsRateLimitPolicy, ClientRateLimitKey.Resolve, 10, TimeSpan.FromHours(1)),
        // Connector credential verification drives a live sign-in against the external provider
        // from this deployment's address, so the ceiling bounds both provider-side lockouts and
        // use of the API as a credential-testing proxy.
        (ConnectorVerifyRateLimitPolicy, ClientRateLimitKey.Resolve, 5, TimeSpan.FromMinutes(5)),
        // The documentation surface (/scalar, /openapi) runs before tenant resolution and
        // authentication, and the reference reads the tenants table and may write that tenant's
        // OAuth client, so it is the one unauthenticated path that reaches the database that
        // early. What bounds the damage is elsewhere: the row holds at most
        // ScalarAuthProvider.MaxRedirectUris entries, and both the tenant resolution and the
        // client id are cached, so a flood mostly costs the page render.
        (DocsRateLimitPolicy, ClientRateLimitKey.Resolve, 30, TimeSpan.FromMinutes(1)),
        // The page-view beacon: one permit per page a person opens. A household or clinic behind
        // one NAT shares the bucket, so the ceiling is far above one person clicking through the
        // app; what it bounds is a script inflating the counts.
        (PageViewRateLimitPolicy, ClientRateLimitKey.Resolve, 120, TimeSpan.FromMinutes(1)),
        // These actions compute over a caller-supplied body rather than over stored data, and
        // reports.read, the scope gating them, is held by every public share link, so an anonymous
        // viewer can post them. The partition is the host rather than the client because what this
        // bounds is one tenant's compute across all of its viewers, and the limiter runs before tenant
        // resolution while the tenant (or share token) is already the subdomain.
        (StatisticsComputeRateLimitPolicy, TenantHostPartitionKey, 60, TimeSpan.FromMinutes(1)),
        // A clock polls its alerts every 10 seconds from each screen it is open on, so a face on
        // a few dozen screens shares one bucket; a receipt is one press per alarm.
        (NoAccountAlertsRateLimitPolicy, NoAccountAlertsPartitionKey, 300, TimeSpan.FromMinutes(1)),
        // A clock reads its values every minute and its chart every five from each screen it is
        // open on, so a face on a few dozen screens fits; the editor's preview is not limited here.
        (ClockFaceDataRateLimitPolicy, ClockFaceDataPartitionKey, 120, TimeSpan.FromMinutes(1)),
        // A press is a person at the screen holding a button, so a face gets a few presses for each
        // alarm, not the polling budget of NoAccountAlertsRateLimitPolicy.
        (ClockAlertActionsRateLimitPolicy, ClockAlertActionsPartitionKey, 30, TimeSpan.FromMinutes(1)),
    ];

    /// <summary>
    /// Rate-limiting policy for the statistics actions that compute over a caller-supplied body.
    /// Named here rather than inline so the guard test asserting every one of them carries it
    /// reads the same value the registration does.
    /// </summary>
    public const string StatisticsComputeRateLimitPolicy = "statistics-compute";

    /// <summary>
    /// Partition key for a policy that bounds one tenant's work across all of its viewers: the request host, lowered.
    /// </summary>
    /// <remarks>
    /// A host is case-insensitive and tenant resolution lower-cases the subdomain it reads, so a
    /// caller sending the same host in another casing reaches the same tenant. The caller writes the
    /// host header, so keying on the raw string would give them a fresh partition for each casing.
    /// </remarks>
    internal static string TenantHostPartitionKey(HttpContext context) =>
        context.Request.Host.Host.ToLowerInvariant();

    /// <summary>
    /// Rate-limiting policy for running a custom report: at most <see cref="CustomReportRunConcurrency"/> runs at once per
    /// tenant host, with up to <see cref="CustomReportRunQueue"/> more waiting. A run holds up to
    /// <see cref="Reports.Datasets.ReportRunCache.MaxHeldReadings"/> glucose points until it ends, so what this bounds is the memory the
    /// runs of one tenant hold together.
    /// </summary>
    public const string CustomReportRunRateLimitPolicy = "custom-report-run";

    /// <summary>The runs of one tenant host that may be in flight at once (<see cref="CustomReportRunRateLimitPolicy"/>).</summary>
    internal const int CustomReportRunConcurrency = 2;

    /// <summary>
    /// The runs of one tenant host that may wait for a place (<see cref="CustomReportRunRateLimitPolicy"/>). One workspace
    /// previews every block at once, up to <see cref="Reports.ReportSpec.MaxPanels"/> of them, and a second workspace or a
    /// quick change of range adds as many again. A queued run has read nothing yet, so it holds only its request.
    /// </summary>
    internal const int CustomReportRunQueue = 2 * Reports.ReportSpec.MaxPanels;

    /// <summary>
    /// Rate-limiting policy for the anonymous alert reads and receipts of a no-account viewer: a
    /// clock face's alerts, and the "seen" a share, guest or clock records.
    /// </summary>
    public const string NoAccountAlertsRateLimitPolicy = "no-account-alerts";

    /// <summary>
    /// Partition key for <see cref="NoAccountAlertsRateLimitPolicy"/>: the request host, lowered,
    /// and the hashed credential the request presents (session or bearer, as
    /// <see cref="TranslationDraftPartitionKey"/> reads them, or a guest session cookie), else the
    /// clock face in the route, else one anonymous bucket for the host.
    /// </summary>
    /// <remarks>
    /// The limiter runs before authentication, so the key reads the request rather than the auth
    /// context, and never the client address, which the caller controls through X-Forwarded-For.
    /// A public share is its own host, so its viewers share a bucket no one without the link can
    /// spend.
    /// </remarks>
    internal static string NoAccountAlertsPartitionKey(HttpContext context)
    {
        var host = context.Request.Host.Host.ToLowerInvariant();
        var cookie = context.RequestServices.GetService<IOptions<OidcOptions>>()?.Value.Cookie;
        var credential =
            (cookie is null ? null : context.Request.Cookies[cookie.AccessTokenName])
            ?? (cookie is null ? null : context.Request.Cookies[cookie.RefreshTokenName])
            ?? context.Request.Cookies[GuestSessionHandler.CookieName]
            ?? TokenCredential(context.Request);

        var who = !string.IsNullOrEmpty(credential)
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(credential)))
            : RouteId(context) ?? AnonymousDraftPartition;
        return $"{host}|{who}";
    }

    /// <summary>
    /// The route's id in one spelling: a <c>{id:guid}</c> route takes every format
    /// <see cref="Guid.TryParse(string?, out Guid)"/> reads, in either case, so the raw value would
    /// give one clock a fresh bucket per spelling.
    /// </summary>
    private static string? RouteId(HttpContext context) =>
        context.Request.RouteValues["id"]?.ToString() is { } raw
            ? Guid.TryParse(raw, out var id) ? id.ToString("N") : raw
            : null;

    /// <summary>
    /// Rate-limiting policy for the values and chart a public clock face serves by its id, which
    /// compute insulin on board, a forecast and time in range on each call.
    /// </summary>
    public const string ClockFaceDataRateLimitPolicy = "clock-face-data";

    /// <summary>
    /// Partition key for <see cref="ClockFaceDataRateLimitPolicy"/>: the request host, lowered, and the
    /// clock face in the route, so every screen showing one face shares its bucket.
    /// </summary>
    internal static string ClockFaceDataPartitionKey(HttpContext context) =>
        $"{context.Request.Host.Host.ToLowerInvariant()}|{RouteId(context)}";

    /// <summary>
    /// Rate-limiting policy for the acknowledge and snooze presses on a public clock face, which
    /// change an alarm for everyone.
    /// </summary>
    public const string ClockAlertActionsRateLimitPolicy = "clock-alert-actions";

    /// <summary>
    /// Partition key for <see cref="ClockAlertActionsRateLimitPolicy"/>: the request host, lowered, and
    /// the clock face in the route, so every screen showing one face shares its bucket.
    /// </summary>
    internal static string ClockAlertActionsPartitionKey(HttpContext context) =>
        ClockFaceDataPartitionKey(context);

    /// <summary>
    /// Rate-limiting policy for the per-session translation draft store.
    /// </summary>
    public const string TranslationDraftsRateLimitPolicy = "translation-drafts";

    /// <summary>
    /// Rate-limiting policy shared by every contribution flow that opens an
    /// upstream pull request (translations, CMS content). One bucket on
    /// purpose: the cost being bounded is PRs on the upstream repository, not
    /// requests to any one endpoint.
    /// </summary>
    public const string ContributionsRateLimitPolicy = "contributions";

    /// <summary>Shared bucket for draft requests that present no credential.</summary>
    internal const string AnonymousDraftPartition = "anonymous";

    /// <summary>
    /// Partition key for the translation-drafts limiter: the hashed credential
    /// the request presents. Not the IP — <c>UseForwardedHeaders</c> takes
    /// the remote address from X-Forwarded-For with no trusted-proxy list,
    /// so the sibling per-IP policies are the wrong model to copy here.
    /// Hashing keeps no token as a dictionary key. Requests with no credential
    /// share one fixed bucket, so an anonymous flood cannot evict an editor's.
    /// Channel precedence follows the handler chain in
    /// <c>AuthenticationMiddleware</c> and is pinned by
    /// <c>TranslationDraftPartitionKeyTests</c>. Two residual bypasses remain,
    /// each needing a platform-admin or api-secret credential to reach;
    /// closing them needs partitioning after authentication.
    /// </summary>
    internal static string TranslationDraftPartitionKey(HttpContext context)
    {
        var cookie = context.RequestServices.GetRequiredService<IOptions<OidcOptions>>().Value.Cookie;
        var credential =
            context.Request.Cookies[cookie.AccessTokenName]
            ?? context.Request.Cookies[cookie.RefreshTokenName]
            ?? TokenCredential(context.Request);

        return string.IsNullOrEmpty(credential)
            ? AnonymousDraftPartition
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(credential)));
    }

    /// <summary>
    /// Every rate-limit policy's partition key, by policy name. The registration reads its keys from
    /// here, and <c>RateLimitPartitionKeyGuardTests</c> calls each entry and fails a registered
    /// policy that has none.
    /// </summary>
    /// <remarks>
    /// The limiter runs before <c>AuthenticationMiddleware</c>, so a key that reads the auth
    /// context sees nothing and collapses into one shared bucket.
    /// </remarks>
    internal static IReadOnlyDictionary<string, Func<HttpContext, string>> RateLimitPartitionKeys()
    {
        var keys = new Dictionary<string, Func<HttpContext, string>>
        {
            [CustomReportRunRateLimitPolicy] = TenantHostPartitionKey,
            [TranslationDraftsRateLimitPolicy] = TranslationDraftPartitionKey,
        };
        foreach (var (policy, partitionKey, _, _) in FixedWindowPolicies)
            keys.Add(policy, partitionKey);
        return keys;
    }

    /// <summary>
    /// Reduces the Authorization header and <c>?token=</c> query parameter to
    /// the one token the handlers would authenticate on, collapsing the
    /// spellings they treat as one credential — hashing each separately would
    /// give one caller a 60/min allowance per variant.
    /// </summary>
    private static string? TokenCredential(HttpRequest request)
    {
        var header = request.Headers.Authorization.FirstOrDefault();

        if (!string.IsNullOrEmpty(header)
            && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var bearer = header["Bearer ".Length..].Trim();
            if (!string.IsNullOrEmpty(bearer))
            {
                return bearer;
            }
        }

        var queryToken = request.Query["token"].FirstOrDefault();
        if (!string.IsNullOrEmpty(queryToken))
        {
            return queryToken.StartsWith(DirectGrantTokenHandler.TokenPrefix, StringComparison.Ordinal)
                ? queryToken
                : DirectGrantTokenHandler.TokenPrefix + queryToken;
        }

        return string.IsNullOrEmpty(header) ? header : header.Trim();
    }

    /// <summary>
    /// Core API utility and calculation services (status, versioning, time queries,
    /// IOB/COB, predictions, statistics, etc.)
    /// </summary>
    public static IServiceCollection AddApiCoreServices(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        // The clock every constructor-injected TimeProvider resolves to, stated here rather than
        // left to AddAuthentication, which TryAdds the same instance in passing.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ActiveTenantSnapshot>();

        services.AddScoped<IStatusService, StatusService>();
        services.AddScoped<IVersionService, VersionService>();
        services.AddSingleton<IXmlDocumentationService, XmlDocumentationService>();
        services.AddScoped<IDocumentProcessingService, DocumentProcessingService>();

        services.AddScoped<ILegacySocketCollection, TreatmentSocketCollection>();
        services.AddScoped<ILegacySocketCollection, EntrySocketCollection>();
        services.AddScoped<ILegacySocketCollection, DeviceStatusSocketCollection>();
        services.AddScoped<ILegacySocketCollection, ProfileSocketCollection>();
        services.AddScoped<ILegacySocketCollection, FoodSocketCollection>();
        services.AddScoped<ILegacySocketCollection, ActivitySocketCollection>();
        services.AddScoped<LegacySocketWriteService>();

        services.AddScoped<IBraceExpansionService, BraceExpansionService>();
        services.AddScoped<ITimeQueryService, TimeQueryService>();

        services.Configure<DbSizeOptions>(configuration.GetSection(DbSizeOptions.SectionName));
        services.Configure<PageCountsOptions>(configuration.GetSection(PageCountsOptions.SectionName));
        services.AddSingleton<PageViewCounter>();
        services.AddHostedService<PageViewCountFlusher>();
        services.AddUsageReports();
        services.AddScoped<IStoreSizeReader, StoreSizeReader>();
        services.AddScoped<IDDataService, DDataService>();
        services.AddScoped<IPropertiesService, PropertiesService>();
        services.AddScoped<IobCobReader>();
        services.AddScoped<IIobCobReader>(sp => sp.GetRequiredService<IobCobReader>());
        services.AddScoped<IIobCobSeriesReader>(sp => sp.GetRequiredService<IobCobReader>());
        services.AddScoped<ISummaryService, SummaryService>();
        // Prediction service — configurable via Predictions:Source (None, DeviceStatus, OrefWasm)
        var predictionSource = PredictionOptions.ResolveSource(configuration);
        switch (predictionSource)
        {
            case PredictionSource.DeviceStatus:
                services.AddScoped<IPredictionService, DeviceStatusPredictionService>();
                break;
            case PredictionSource.OrefWasm:
                services.AddScoped<IPredictionService, PredictionService>();
                break;
            case PredictionSource.None:
            default:
                break;
        }

        services.AddScoped<IIobCalculator, IobCalculator>();
        services.AddScoped<ICobCalculator, CobCalculator>();
        services.AddScoped<IAr2Service, Ar2Service>();
        services.AddScoped<IBolusWizardService, BolusWizardService>();
        services.AddScoped<IBolusWizardPreviewReader, BolusWizardPreviewReader>();

        services.AddScoped<IAuthorizationService, AuthorizationService>();
        services.AddScoped<IHubTokenAuthorizer, HubTokenAuthorizer>();
        services.AddScoped<IAlexaService, AlexaService>();

        services.AddScoped<IStatisticsService, StatisticsService>();
        services.AddScoped<ISensorIntegrityService, SensorIntegrityService>();
        services.AddScoped<IErroneousReadingsService, ErroneousReadingsService>();
        services.AddScoped<GlucoseGapsService>();

        services.AddScoped<IConnectorHealthService, ConnectorHealthService>();

        // GitHub issue creation
        services.Configure<GitHubIssueOptions>(configuration.GetSection("GitHub"));
        services.AddSingleton<GitHubIssueService>();
        services.AddScoped<ISupportDiagnosticsService, SupportDiagnosticsService>();

        services.Configure<GitHubContributionOptions>(configuration.GetSection("GitHub"));
        services.AddSingleton<GitHubPrClient>();
        services.AddSingleton<ITranslationContributionService, GitHubTranslationService>();
        services.AddSingleton<IContentContributionService, GitHubContentService>();

        services.AddSingleton<IOwnerNoticeLedger, OwnerNoticeLedger>();
        services.AddSingleton<OwnerNotices>();
        services.AddSingleton<IConnectorSignInNotices, ConnectorSignInNotices>();

        // Notices from the operator and connected apps for members' notification trays
        services.AddSingleton<IExternalNotificationLedger, ExternalNotificationLedger>();
        services.AddScoped<IExternalNotificationService, ExternalNotificationService>();

        // Release check: notices to tenant owners about new and newly installed releases
        services.Configure<ReleaseCheckOptions>(configuration.GetSection(ReleaseCheckOptions.SectionName));
        services.AddSingleton(RunningRelease.FromAssembly());
        services.AddSingleton<IReleaseSource, GitHubReleaseClient>();
        services.AddSingleton<IAutoUpdateProbe, WatchtowerProbe>();
        services.AddHttpClient(WatchtowerProbe.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(5));
        services.AddSingleton<ReleaseStatusService>();
        services.AddScheduledJob<ReleaseNoticeJob>();

        services.AddSingleton<InstanceKeyCheck>();
        services.AddTransient<UndecryptableSecretScanner>();
        services.AddHostedService<InstanceKeyChangeService>();
        services.AddScheduledJob<KeyRingNoticeJob>();
        services.AddSingleton<IDatabaseDisk, DatabaseDisk>();
        services.AddScheduledJob<LowDiskNoticeJob>();
        services.AddScheduledJob<MyLifeEndingNoticeJob>();
        services.AddScheduledJob<FingerSticksOnlyNoticeJob>();

        services.AddScoped<ITranslationDraftService, TranslationDraftService>();

        return services;
    }

    /// <summary>
    /// Registers every rate-limit policy, each partitioned by its entry in <see cref="RateLimitPartitionKeys"/>.
    /// </summary>
    internal static IServiceCollection AddApiRateLimiting(this IServiceCollection services)
    {
        var partitionKeys = RateLimitPartitionKeys();

        services.AddRateLimiter(options =>
        {
            foreach (var (policy, _, permitLimit, window) in FixedWindowPolicies)
            {
                options.AddPolicy(
                    policy,
                    context => policy == OAuthTokenRateLimitPolicy && RefreshRequestLimitMiddleware.HasCounted(context)
                        ? RateLimitPartition.GetNoLimiter(nameof(RefreshRequestLimiter))
                        : RateLimitPartition.GetFixedWindowLimiter(
                            partitionKey: partitionKeys[policy](context),
                            factory: _ => new FixedWindowRateLimiterOptions
                            {
                                PermitLimit = permitLimit,
                                Window = window,
                                QueueLimit = 0,
                            }
                        )
                );
            }

            // A run that finds the tenant already running its limit waits its turn, oldest first, and
            // one past the queue is refused. A queued run has read nothing, so it holds only its
            // request; the memory a run holds is what the limit bounds.
            options.AddPolicy(
                CustomReportRunRateLimitPolicy,
                context =>
                    RateLimitPartition.GetConcurrencyLimiter(
                        partitionKey: partitionKeys[CustomReportRunRateLimitPolicy](context),
                        factory: _ => new ConcurrencyLimiterOptions
                        {
                            PermitLimit = CustomReportRunConcurrency,
                            QueueLimit = CustomReportRunQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        }
                    )
            );

            // Translation drafts: 60 per session per minute, sliding. Autosave
            // batches every 800ms while typing, so the ceiling has to clear
            // normal editing while still bounding the per-call database work an
            // editor session can force. Partitioned by credential rather than
            // IP because the caller controls X-Forwarded-For; see
            // TranslationDraftPartitionKey.
            options.AddPolicy(
                TranslationDraftsRateLimitPolicy,
                context =>
                    RateLimitPartition.GetSlidingWindowLimiter(
                        partitionKey: partitionKeys[TranslationDraftsRateLimitPolicy](context),
                        factory: _ => new SlidingWindowRateLimiterOptions
                        {
                            PermitLimit = 60,
                            Window = TimeSpan.FromMinutes(1),
                            SegmentsPerWindow = 6,
                            QueueLimit = 0,
                        }
                    )
            );

            options.OnRejected = (context, ct) => new ValueTask(RateLimitRejection.WriteAsync(
                context.HttpContext,
                context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? retryAfter : null,
                ct));
        });
        services.AddSingleton<RefreshRequestLimiter>();
        services.AddSingleton<DelegatedConnectorSyncLimiter>();
        services.AddSingleton<GuestActivationLimiter>();
        services.AddSingleton<TeamCreationLimiter>();
        services.AddSingleton<WrappedLinkCreateLimiter>();
        services.AddSingleton<TeamRenameLimiter>();
        services.AddSingleton<AlertTestFireLimiter>();
        services.AddSingleton<AlertReplayLimiter>();

        return services;
    }

    /// <summary>
    /// Authentication, authorization, identity providers, multitenancy,
    /// and auth middleware handlers.
    /// </summary>
    public static IServiceCollection AddAuthenticationAndIdentity(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        // Options
        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.SectionName));
        services.PostConfigure<JwtOptions>(options =>
        {
            if (string.IsNullOrEmpty(options.SecretKey))
            {
                options.SecretKey =
                    configuration[$"Parameters:{ServiceNames.Parameters.InstanceKey}"]
                    ?? configuration[ServiceNames.ConfigKeys.InstanceKey]
                    ?? throw new InvalidOperationException(
                        "JWT signing key could not be derived: instance key is not configured.");
            }
        });
        services.AddOptions<OidcOptions>()
            .Bind(configuration.GetSection(OidcOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<OidcOptions>, ConfiguredOidcIssuersValidator>();
        services.Configure<PlatformOptions>(configuration.GetSection(PlatformOptions.SectionName));
        // Auth services
        services.AddScoped<IAuthAuditService, AuthAuditService>();
        services.AddScoped<IDirectGrantService, DirectGrantService>();
        services.AddScoped<IJwtService, JwtService>();
        services.AddScoped<ILoginCodeService, LoginCodeService>();
        services.AddScoped<MemberRecoveryEligibility>();
        services.AddScoped<RecoverySession>();
        services.AddScoped<AccountLinkService>();
        services.AddSingleton<RecoveryLinkRequests>();
        services.AddSingleton<IAccountLinkDelivery, OperatorWebhookLinkDelivery>();
        services.AddSingleton<IAccountLinkRoute>(sp => sp.GetRequiredService<IAccountLinkDelivery>());
        services.AddOperatorWebhookClient(OperatorWebhook.AccountLinkClient);
        services.AddOperatorWebhookClient(OperatorWebhook.SlugValidationClient);
        services.AddOperatorWebhookClient(OperatorWebhook.UsernameValidationClient);
        services.AddOperatorWebhookClient(OperatorWebhook.ReferralLinkClient);
        services.AddOperatorWebhookClient(OperatorWebhook.EmailConfirmedClient);
        services.AddSingleton<IEmailConfirmedNotifier, OperatorWebhookEmailConfirmedNotifier>();
        services.AddScoped<IRefreshTokenService, RefreshTokenService>();
        services.AddScoped<CallerSessionLiveness>();
        services.AddSingleton<IRotationSuccessorCache, RotationSuccessorCache>();
        services.AddScoped<ISubjectService, SubjectService>();
        services.AddScoped<ISubjectDeletion, SubjectDeletion>();
        services.AddScoped<ISessionService, SessionService>();
        services.AddScoped<SignInCompletion>();
        services.AddScoped<PasskeyEnrolment>();
        services.AddScoped<PendingIdentityLinkService>();
        services.AddSingleton<SignInMethodAddedNotifier>();
        services.AddScoped<IRoleService, RoleService>();
        services.AddSingleton<ConfiguredOidcProviderIds>();
        services.AddScoped<IOidcProviderService, OidcProviderService>();
        services.AddScoped<IOidcAuthService, OidcAuthService>();
        services.AddScoped<IOidcProviderGrantService, OidcProviderGrantService>();
        services.AddSingleton<IOidcConfigurationSource, OidcConfigurationSource>();
        services.AddScoped<AppleNotificationService>();
        services.AddScoped<PlatformAdminBootstrapService>();

        // OAuth services
        services.AddScoped<IOAuthClientService, OAuthClientService>();
        services.AddSingleton<RedirectUriValidator>();
        services.AddScoped<IOAuthGrantService, OAuthGrantService>();
        services.AddScoped<IJwtCredentialValidator, JwtCredentialValidator>();
        services.AddScoped<IOAuthTokenService, OAuthTokenService>();
        services.AddScoped<IOAuthDeviceCodeService, OAuthDeviceCodeService>();
        services.AddScoped<IMemberInviteService, MemberInviteService>();
        services.AddScoped<ITenantCreationInviteService, TenantCreationInviteService>();
        services.AddScoped<IMembershipRequestService, MembershipRequestService>();
        services.AddScoped<IAccessRequestService, AccessRequestService>();
        services.AddScoped<IGuestLinkService, GuestLinkService>();
        services.AddSingleton<IOAuthTokenRevocationCache, OAuthTokenRevocationCache>();
        services.AddScheduledJob<OAuthCodeCleanupJob>();
        services.AddScheduledJob<OAuthStepUpTokenCleanupJob>();
        services.AddScheduledJob<SpentPasskeyChallengeCleanupJob>();
        services.AddScheduledJob<PendingIdentityLinkCleanupJob>();
        services.AddScheduledJob<TrustedDeviceCleanupJob>();
        services.AddScheduledJob<AbandonedEnrolmentCleanupJob>();
        services.AddScheduledJob<RefreshTokenCleanupJob>();
        services.AddScheduledJob<MembershipLapseJob>();

        services.AddHostedService<AuthorizationSeedService>();

        services.AddSingleton<GuestSessionCacheService>();
        services.AddScoped<GrantRevocationService>();
        services.AddScoped<GrantConsentService>();
        services.AddSingleton<PublicAccessCacheService>();
        services.AddSingleton<ShareTokenCacheService>();
        // Same instance behind the seam, so the cache is shared rather than duplicated.
        services.AddSingleton<IShareTokenResolver>(sp => sp.GetRequiredService<ShareTokenCacheService>());
        services.AddSingleton<IShareTokenGenerator, ShareTokenGenerator>();
        services.AddScoped<IShareLinkService, ShareLinkService>();
        services.AddScoped<ITenantAppearanceReader>(sp => sp.GetRequiredService<IShareLinkService>());
        services.AddScoped<ITenantGlucoseUnits, TenantGlucoseUnits>();
        services.AddScoped<SubjectGlucoseUnits>();
        services.AddScoped<SubjectTimeFormat>();
        // Singleton because its consumer runs at startup outside any request scope; it creates its
        // own scope per notification.
        services.AddSingleton<IShareLinkRotatedNotifier, ShareLinkRotatedNotifier>();

        // Passkey (WebAuthn/FIDO2) services
        services.AddScoped<IPasskeyService, PasskeyService>();
        services.AddScoped<IRecoveryCodeService, RecoveryCodeService>();
        services.AddScoped<ITotpService, TotpService>();
        services.AddSingleton<StepUpCodeAttempts>();
        services.AddScoped<ITrustedDeviceService, TrustedDeviceService>();
        // Derive WebAuthn RP config from the base domain (single source of truth). Blank counts as
        // unset: it is what the shipped .env.example leaves behind, and an origin built from it is
        // one Fido2Configuration refuses to parse.
        var configuredBaseDomain = configuration[BaseDomainOptions.ConfigKey];
        var baseDomain = string.IsNullOrWhiteSpace(configuredBaseDomain)
            ? "localhost:1612"
            : configuredBaseDomain;
        var rpId = baseDomain.Split(':')[0]; // hostname without port
        var origin = new BaseDomainOptions { BaseDomain = baseDomain }.PublicOrigin!;
        // Options only: PasskeyService builds each ceremony's relying party from them through
        // IOptionsFactory, so no Fido2Configuration instance is shared between ceremonies.
        services.Configure<Fido2Configuration>(options =>
        {
            options.RPID = rpId;
            options.RPName = "Nocturne";
            options.Origins = new HashSet<string> { origin };
        });

        // Base domain (used by tenant resolution, OIDC redirects, etc.)
        services.Configure<BaseDomainOptions>(opts =>
            opts.BaseDomain = configuration[BaseDomainOptions.ConfigKey] ?? ""
        );

        // Derive the session-, state-, and platform-access cookie Domain attributes from the base
        // domain, in one place, so every writer and deleter of those cookies agrees on their scope.
        services.PostConfigure<OidcOptions>(opts =>
            SessionCookieExtensions.ApplyCookieDomainDefaults(opts, baseDomain)
        );

        // Operator (SaaS platform policy)
        services.AddOptions<OperatorConfiguration>()
            .Bind(configuration.GetSection(OperatorConfiguration.SectionName))
            .Validate(config =>
            {
                if (config.Support.AccountBilling is { } ab)
                    return !string.IsNullOrWhiteSpace(ab.Url);
                return true;
            }, "Operator:Support:AccountBilling:Url is required when AccountBilling is configured")
            .Validate(config =>
            {
                if (config.Support.AccountPortal is { } portal)
                    return !string.IsNullOrWhiteSpace(portal.Url);
                return true;
            }, "Operator:Support:AccountPortal:Url is required when AccountPortal is configured")
            .Validate(
                config => OperatorConfiguration.IsUnsetOrAbsoluteHttpUrl(config.AccountLinkWebhookUrl),
                "Operator:AccountLinkWebhookUrl must be an absolute http or https URL")
            .Validate(
                config => OperatorConfiguration.IsUnsetOrAbsoluteHttpUrl(config.ReferralLinkWebhookUrl),
                "Operator:ReferralLinkWebhookUrl must be an absolute http or https URL")
            .Validate(
                config => OperatorConfiguration.IsUnsetOrAbsoluteHttpUrl(config.EmailConfirmedWebhookUrl),
                "Operator:EmailConfirmedWebhookUrl must be an absolute http or https URL")
            .ValidateOnStart();

        services.AddScoped<ITenantAccessor, HttpContextTenantAccessor>();
        services.AddScoped<IOnlySite, OnlySite>();
        services.AddSingleton<IPrivateAddressRule, PrivateAddressRule>();
        services.AddSingleton(new PrivateOrigins(OutboundDestination.SystemResolver));
        services.AddScoped<ITenantOwnerResolver, TenantOwnerResolver>();
        services.AddScoped<ITenantMemberService, TenantMemberService>();
        services.AddScoped<ITenantRoleService, TenantRoleService>();
        services.AddScoped<TeamAccessService>();
        services.AddScoped<SiteNotices>();
        services.AddScoped<TeamRenameAnnouncer>();
        services.AddScoped<TeamStaffAnnouncer>();
        services.AddScoped<DirectMembership>();
        services.AddScoped<ITenantService, TenantService>();
        services.AddScoped<IUnitsAndTimezoneService, UnitsAndTimezoneService>();
        services.AddScoped<ITenantOverviewService, TenantOverviewService>();
        services.AddScoped<IGlucoseStatusClassifier, GlucoseStatusClassifier>();
        services.AddScoped<IInstanceSetupState, InstanceSetupState>();
        services.AddScoped<DemoTenantService>();
        services.AddScoped<IDemoPersonaReader>(sp => sp.GetRequiredService<DemoTenantService>());
        services.AddScoped<ScalarAuthProvider>();

        // Shared by InstanceKeyHandler (authentication) and TenantSetupMiddleware
        // (setup-gate bypass) so instance-key validation rules live in one place.
        services.AddSingleton<IInstanceKeyValidator, InstanceKeyValidator>();

        services.AddSingleton<LastUsedClaims>();

        // Auth handlers (executed in priority order, lowest first)
        services.AddSingleton<IAuthHandler, PlatformAccessCookieHandler>();
        services.AddSingleton<IAuthHandler, SessionCookieHandler>();
        services.AddSingleton<IAuthHandler, GuestSessionHandler>();
        services.AddSingleton<GuestSessionHandler>(); // For direct cookie-setting use
        services.AddSingleton<IAuthHandler, InstanceKeyHandler>();
        services.AddSingleton<IAuthHandler, OAuthAccessTokenHandler>();
        services.AddSingleton<IAuthHandler, DirectGrantTokenHandler>();
        services.AddSingleton<IAuthHandler, SessionBearerHandler>();
        services.AddSingleton<IAuthHandler, ApiKeyHandler>();

        // OIDC provider discovery HTTP client. The issuer URL is tenant configuration, and the
        // unsaved-provider test button hands the caller the status of whatever it reached. Redirects
        // stay on — an issuer that redirects its discovery path is ordinary, and the pin applies to
        // every hop's connect anyway.
        services.AddHttpClient(
            "OidcProvider",
            client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                // Discovery documents, key sets, tokens and user profiles are kilobytes long.
                client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
            }
        ).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = new PinnedConnector(OutboundAddressPolicy.NotLinkLocal).ConnectAsync,
            // OidcConfigurationSource holds one client for the life of the process.
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        });

        services.AddSingleton<ClientAddressResolver>();
        services.AddApiRateLimiting();

        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="TJob"/> with <see cref="JobScheduler"/>, which runs it from the job ledger.
    /// </summary>
    public static IServiceCollection AddScheduledJob<TJob>(this IServiceCollection services)
        where TJob : class, IScheduledJob
    {
        services.AddSingleton<IScheduledJob, TJob>();
        return services;
    }

    /// <summary>
    /// Domain CRUD services for entries, treatments, device status, profiles,
    /// food, activities, trackers, and all other data-owning services.
    /// </summary>
    public static IServiceCollection AddDomainServices(this IServiceCollection services)
    {
        services.AddMetrics();
        services.AddSingleton<JobMetrics>();
        services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddMeter(JobMetrics.MeterName));
        services.AddOptions<JobSchedulerOptions>().BindConfiguration(JobSchedulerOptions.SectionName);
        services.AddHostedService<JobScheduler>();

        // Demo mode
        services.AddSingleton<IDemoModeService, DemoModeService>();
        services.AddScoped<DemoReadScope>();
        services.AddSingleton<DemoUISettingsProxy>();

        services.AddSingleton<CacheFlights>();
        services.AddScoped<ITenantCache, TenantCache>();
        services.AddScoped<ILegacyReadCacheInvalidation, LegacyReadCacheInvalidation>();
        services.AddScoped<IRecordChangeSubscriber, LegacyReadCacheSubscriber>();
        services.AddScoped<IRecordChangeSubscriber, GlucoseFirstArrivalsInvalidation>();
        services.AddScoped<IRecordChangeSubscriber, DataExclusionRecordChangeSubscriber>();
        services.AddScoped<IRecordChangeSubscriber, PatientTimezoneChangeSubscriber>();

        // Stryker disable once Statement : only ServiceProviderValidationTests resolves the registrations, an integration test Stryker.NET does not run
        services.AddScoped<LegacyTreatmentRepositories>();
        services.AddScoped<IV4ToLegacyProjectionService, V4ToLegacyProjectionService>();

        // Core domain services
        services.AddScoped<HiddenTreatmentCopies>();
        services.AddScoped<TreatmentTelling>();
        services.AddScoped<IRecordChangeSubscriber>(sp => sp.GetRequiredService<HiddenTreatmentCopies>());
        services.AddScoped<ServedRowChanges>();
        services.AddScoped<ServedFoodNames>();
        services.AddScoped<V4TreatmentWrites>();
        services.AddScoped<V4ActivityWrites>();
        services.AddScoped<V4TreatmentChanges>();
        services.AddScoped<IRecordChangeSubscriber>(sp => sp.GetRequiredService<V4TreatmentChanges>());
        services.AddScoped<IV4TreatmentWrites>(sp => sp.GetRequiredService<V4TreatmentChanges>());
        services.AddScoped<ITreatmentService, TreatmentService>();
        services.AddScoped<ITreatmentStore, TreatmentReadService>();
        services.AddScoped<Nocturne.Core.Contracts.Uploads.IRejectedUploadRecorder, Nocturne.API.Services.Uploads.RejectedUploadRecorder>();
        services.AddScoped<ITreatmentCache, TreatmentCacheAdapter>();
        services.AddScoped<SignalRTreatmentEventSink>();
        services.AddScoped<IDataEventSink<Treatment>>(sp =>
        {
            var sinks = new List<IDataEventSink<Treatment>>
            {
                sp.GetRequiredService<SignalRTreatmentEventSink>(),
            };
            var writeBack = sp.GetService<NightscoutTreatmentWriteBackSink>();
            if (writeBack is not null) sinks.Add(writeBack);

            return new CompositeDataEventSink<Treatment>(
                sinks,
                sp.GetService<ILogger<CompositeDataEventSink<Treatment>>>());
        });
        services.AddScoped<IEntryService, EntryService>();
        services.AddScoped<IEntryStore, EntryReadService>();
        services.AddScoped<IEntryCache, EntryCacheAdapter>();
        services.AddScoped<SignalREntryEventSink>();
        services.AddScoped<IDataEventSink<Entry>>(sp =>
        {
            var sinks = new List<IDataEventSink<Entry>>
            {
                sp.GetRequiredService<SignalREntryEventSink>(),
            };
            var writeBack = sp.GetService<OverlappedWriteBack<Entry>>();
            if (writeBack is not null) sinks.Add(writeBack);

            return new CompositeDataEventSink<Entry>(
                sinks,
                sp.GetService<ILogger<CompositeDataEventSink<Entry>>>());
        });
        services.AddScoped<IStateSpanService, StateSpanService>();
        services.AddScoped<IDataExclusionService, DataExclusionService>();
        services.AddScoped<DataExclusionCacheInvalidation>();
        services.AddScoped<ISleepService, SleepService>();
        services.AddScoped<CallerWeekStart>();
        services.AddScoped<ISleepReportService, SleepReportService>();
        services.AddScoped<IDeviceStatusService, DeviceStatusService>();
        services.AddScoped<IDeviceStatusStore, DeviceStatusProjectionService>();
        services.AddScoped<IDataEventSink<DeviceStatus>>(sp =>
        {
            var sinks = new List<IDataEventSink<DeviceStatus>>();
            var writeBack = sp.GetService<OverlappedWriteBack<DeviceStatus>>();
            if (writeBack is not null) sinks.Add(writeBack);
            return new CompositeDataEventSink<DeviceStatus>(
                sinks,
                sp.GetService<ILogger<CompositeDataEventSink<DeviceStatus>>>());
        });
        services.AddScoped<IBatteryService, BatteryService>();
        services.AddScoped<IProfileWriteService, ProfileWriteService>();
        services.AddScoped<IProfileDeletionService, ProfileDeletionService>();
        services.AddScoped<DetachedUpstreamRemoval>();
        services.AddScoped<ProfileOrigins>();
        services.AddScoped<IProfileOrigins>(sp => sp.GetRequiredService<ProfileOrigins>());
        services.AddScoped<IHandEnteredProfiles, HandEnteredProfiles>();
        services.AddScoped<Services.ProfileActivations.ScheduleConvention>();
        services.AddScoped<IProfileActivationResolver, Services.ProfileActivations.ProfileActivationResolver>();
        services.AddScoped<Services.ProfileActivations.ProfileActivationWriter>();
        services.AddScoped<Services.ProfileActivations.NativeProfileSwitches>();
        services.AddScoped<Services.ProfileActivations.UploadedProfileSwitches>();
        services.AddScoped<IActiveProfileResolver, ActiveProfileResolver>();
        services.AddScoped<ProfileVersionCache>();
        services.AddScoped<ProfileStoreTimelineSource>();
        services.AddScoped<IProfileMoveStamper, ProfileMoveStamper>();
        services.AddScoped<IBasalRateResolver, BasalRateResolver>();
        services.AddScoped<IBasalSegmentService, BasalSegmentService>();
        services.AddScoped<IActiveProfileSchedulesService, ActiveProfileSchedulesService>();
        services.AddScoped<IProfileHistoryService, ProfileHistoryService>();
        services.AddScoped<Services.Profiles.ProfileHistoryGlucoseReader>();
        services.AddScoped<ISensitivityResolver, SensitivityResolver>();
        services.AddScoped<ICarbRatioResolver, CarbRatioResolver>();
        services.AddScoped<ITargetRangeResolver, TargetRangeResolver>();
        services.AddScoped<ITherapySettingsResolver, TherapySettingsResolver>();
        services.AddScoped<ITherapyTimelineResolver, TherapyTimelineResolver>();
        services.AddScoped<Services.Glucose.IProfileSnapshotService, Services.Glucose.ProfileSnapshotService>();
        services.AddScoped<IProfileProjectionService, ProfileProjectionService>();
        services.AddScoped<RemoteControlRegistrations>();
        services.AddScoped<IRemoteControlRegistrationPurge>(sp => sp.GetRequiredService<RemoteControlRegistrations>());
        services.AddScoped<IDataEventSink<Profile>>(sp =>
        {
            var sinks = new List<IDataEventSink<Profile>>();
            var writeBack = sp.GetService<OverlappedWriteBack<Profile>>();
            if (writeBack is not null) sinks.Add(writeBack);
            return new CompositeDataEventSink<Profile>(
                sinks,
                sp.GetService<ILogger<CompositeDataEventSink<Profile>>>());
        });

        // Food services
        services.AddFoodServices();
        services.AddScoped<IConnectorFoodEntryService, ConnectorFoodEntryService>();
        services.AddScoped<ITreatmentFoodService, TreatmentFoodService>();
        services.AddScoped<IUserFoodFavoriteService, UserFoodFavoriteService>();
        services.AddScoped<IMealMatchLinker, MealMatchLinker>();
        services.AddScoped<IMealMatchingService, MealMatchingService>();
        services.AddScoped<IMealReadService, MealReadService>();
        services.AddScoped<INoteAuthors, NoteAuthors>();

        // Activity and health metric services
        services.AddScoped<IActivityService, ActivityService>();
        services.AddScoped<IDataEventSink<Activity>>(sp =>
        {
            var sinks = new List<IDataEventSink<Activity>>();
            var writeBack = sp.GetService<OverlappedWriteBack<Activity>>();
            if (writeBack is not null) sinks.Add(writeBack);
            return new CompositeDataEventSink<Activity>(
                sinks,
                sp.GetService<ILogger<CompositeDataEventSink<Activity>>>());
        });
        services.AddScoped<IHealthSourceRule, HealthSourceRule>();
        services.AddScoped<IHeartRateService, HeartRateService>();
        services.AddScoped<IBodyWeightService, BodyWeightService>();
        services.AddScoped<IFluidIntakeService, FluidIntakeService>();
        services.AddScoped<IStepCountService, StepCountService>();

        services.AddScoped<ILegacyFallbackService, LegacyFallbackService>();
        services.AddScoped<IDeviceAgeService, DeviceAgeService>();
        services.AddScoped<ISensorSessionInferenceService, SensorSessionInferenceService>();
        services.AddSingleton<ISensorSessionInferenceRunner, SensorSessionInferenceRunner>();
        services.AddScheduledJob<SensorSessionInferenceJob>();
        services.AddScheduledJob<SensorSessionCleanupJob>();

        // Device resolution
        services.AddScoped<IDeviceService, DeviceService>();
        services.AddScoped<IPatientDeviceStamper, PatientDeviceStamper>();
        services.AddScoped<DeviceDateClockResolver>();
        services.AddScoped<IDeviceReattributionService, DeviceReattributionService>();
        services.AddScoped<IPatientDeviceHistory, PatientDeviceHistory>();

        // Canonical glucose stream (single-stream view for v1/v3, alarms, unfiltered analytics)
        services.AddScoped<ICanonicalGlucoseService, CanonicalGlucoseService>();
        services.AddScoped<IPrimaryCgm, PrimaryCgm>();

        // Coach marks
        services.AddScoped<ICoachMarkService, CoachMarkService>();

        // Setup hub
        services.AddScoped<ISetupHubService, SetupHubService>();
        services.AddScoped<ITherapySettingGapReader, TherapySettingGapReader>();
        services.AddScoped<ISetupHubItem, ConnectDataItem>();
        services.AddScoped<ISetupHubItem, DevicesItem>();
        services.AddScoped<DeviceSetupService>();
        services.AddScoped<ISetupHubItem, TherapyItem>();
        services.AddScoped<ITherapySetupService, TherapySetupService>();
        services.AddScoped<ISetupHubItem, SharingItem>();
        services.AddScoped<ISetupHubItem, AboutItem>();

        // Timezone timeline (fake-UTC connector conversion + travel/relocation)
        services.AddScoped<ITimezoneTimelineService, TimezoneTimelineService>();
        services.AddScoped<IDeviceClockService, DeviceClockService>();

        // UI and display
        services.AddScoped<IUISettingsService, UISettingsService>();
        services.AddScoped<
            IMyFitnessPalMatchingSettingsService,
            MyFitnessPalMatchingSettingsService
        >();
        services.AddScoped<IClockFaceService, ClockFaceService>();
        services.AddScoped<ClockFaceDataService>();
        services.AddScoped<IWidgetSummaryService, WidgetSummaryService>();
        // Basal series builder (used by chart data pipeline and reports endpoint)
        services.AddScoped<IBasalSeriesBuilder, BasalSeriesBuilder>();

        services.AddScoped<ProfileLoadStage>();
        services.AddScoped<DataFetchStage>();
        services.AddScoped<IobCobComputeStage>();
        services.AddScoped<DtoMappingStage>();

        // The stages run in the order of this array, not the order they were registered in.
        services.AddScoped<IEnumerable<IChartDataStage>>(sp => new IChartDataStage[]
        {
            sp.GetRequiredService<ProfileLoadStage>(),
            sp.GetRequiredService<DataFetchStage>(),
            sp.GetRequiredService<IobCobComputeStage>(),
            sp.GetRequiredService<DtoMappingStage>(),
        });

        services.AddScoped<IChartDataAssembler, DashboardChartDataAssembler>();
        services.AddScoped<IChartNotes, ChartNotes>();
        services.AddScoped<IChartDataService, ChartDataService>();
        services.AddScoped<IActogramReportService, ActogramReportService>();
        services.AddScoped<IShareClockReader, ShareClockReader>();
        services.AddScoped<IExtendedBolusSchedule, ExtendedBolusSchedule>();
        services.AddScoped<TenantClockResolver>();
        services.AddScoped<ExerciseTimeReader>();
        services.AddScoped<ILoopAnalysisService, LoopAnalysisService>();
        services.AddScoped<IExerciseAdjustmentService, ExerciseAdjustmentService>();
        services.AddScoped<IDataOverviewService, DataOverviewService>();
        services.AddScoped<Nocturne.API.Services.Wrapped.WrappedCalendar>();
        services.AddScoped<Nocturne.API.Services.Wrapped.WrappedDataReader>();
        services.AddScoped<Nocturne.API.Services.Wrapped.IWrappedService, Nocturne.API.Services.Wrapped.WrappedService>();
        services.AddScoped<Nocturne.API.Services.Wrapped.IWrappedLinkService, Nocturne.API.Services.Wrapped.WrappedLinkService>();
        services.AddScoped<Nocturne.API.Services.Wrapped.WrappedPublicReader>();
        services.AddSingleton<Nocturne.Core.Contracts.Platform.IReferralLinkSource, Nocturne.API.Services.Platform.OperatorWebhookReferralLinkSource>();
        services.AddScheduledJob<Nocturne.API.Services.Wrapped.WrappedLinkPurgeJob>();

        return services;
    }

    /// <summary>
    /// The food catalog's <see cref="IFoodService"/> and the event sink it announces through, which
    /// writes back to Nightscout when a write-back sink is registered.
    /// </summary>
    public static IServiceCollection AddFoodServices(this IServiceCollection services)
    {
        services.AddScoped<IFoodService, FoodService>();
        services.AddScoped<IDataEventSink<Food>>(sp =>
        {
            var sinks = new List<IDataEventSink<Food>>();
            var writeBack = sp.GetService<OverlappedWriteBack<Food>>();
            if (writeBack is not null) sinks.Add(writeBack);
            return new CompositeDataEventSink<Food>(
                sinks,
                sp.GetService<ILogger<CompositeDataEventSink<Food>>>());
        });
        return services;
    }

    /// <summary>
    /// Glucose processing, AID detection and the decomposition pipeline. Infrastructure registers
    /// the V4 repositories.
    /// </summary>
    public static IServiceCollection AddV4Infrastructure(this IServiceCollection services)
    {
        // Glucose processing
        services.AddScoped<IGlucoseProcessingConfigProvider, GlucoseProcessingConfigProvider>();
        services.AddScoped<IGlucoseProcessingResolver, GlucoseProcessingResolver>();

        // AID Detection Strategies and Metrics Service
        services.AddSingleton<IAidDetectionStrategy, ApsSnapshotStrategy>();
        services.AddSingleton<IAidDetectionStrategy, TbrBasedStrategy>();
        services.AddSingleton<IAidDetectionStrategy, NoAidStrategy>();
        services.AddScoped<IAidMetricsService, AidMetricsService>();
        services.AddScoped<AidSystemMetricsReader>();
        services.AddScoped<TreatmentRecordsReader>();
        services.AddScoped<InsulinDeliveryReader>();
        services.AddScoped<CurrentBasalReader>();
        services.AddScoped<RangeAnalyticsReader>();
        services.AddScoped<ReviewFiguresReader>();
        services.AddScoped<PunchCardReader>();
        services.AddScoped<TimeInRangeTrendReader>();

        // V4 Decomposers
        services.AddScoped<IEntryDecomposer, EntryDecomposer>();
        services.AddScoped<RelativeTempBasalRates>();
        services.AddScoped<ITempBasalRateReresolver, TempBasalRateReresolver>();
        services.AddScoped<ILoopClosedLoopStamper, LoopClosedLoopStamper>();
        services.AddScheduledJob<ProfileVersionsMovedJob>();
        services.AddScoped<RemovedPumpEvents>();
        services.AddScoped<ITreatmentDecomposer, TreatmentDecomposer>();
        // Stryker disable once Statement : registration is read by the integration ServiceProviderValidationTests, which Stryker.NET does not run
        services.AddSingleton<SkippedTreatmentMemo>();
        services.AddScheduledJob<RetireInvalidTreatmentsJob>();
        services.AddScheduledJob<RetireGlookoGraphCarbsJob>();
        services.AddScheduledJob<RepairBatchCorrelationIdsJob>();
        services.AddScheduledJob<RepairDoubledMealsJob>();
        services.AddScheduledJob<AapsIcfgInsulinRepairJob>();
        services.AddScheduledJob<LegacyIdCaseBackfillJob>();
        // Stryker disable once Statement : registration is read by the Postgres integration ScheduledJobRegistrationTests, which Stryker.NET does not run
        services.AddScheduledJob<LegacyIdCaseProfileBackfillJob>();
        services.AddScheduledJob<WireHashBackfillJob>();
        services.AddScoped<PumpModeFolder>();
        services.AddScoped<IPumpModeFolder, WrittenPumpModeFolder>();
        services.AddScoped<AidConfigurationRecorder>();
        services.AddScoped<IRecordChangeSubscriber>(sp => sp.GetRequiredService<AidConfigurationRecorder>());
        services.AddScoped<AidConfigurationHistoryReader>();
        services.AddScheduledJob<AidConfigurationBackfillJob>();
        services.AddScoped<IDeviceStatusDecomposer, DeviceStatusDecomposer>();
        services.AddScoped<IStatusOverrideKeeper, DeviceStatusDecomposer>();
        services.AddScheduledJob<ApsSnapshotCurvesJob>();
        services.AddScheduledJob<TrioTargetBackfillJob>();
        services.AddScheduledJob<TempBasalOriginCorroborationJob>();
        services.AddScheduledJob<AapsScheduledRateJob>();
        services.AddScheduledJob<AapsScheduledRateBackfillJob>();
        services.AddScheduledJob<RefoldCutShortPumpModeSpansJob>();
        services.AddScheduledJob<RefoldOverlappingPumpSuspensionsJob>();
        services.AddScheduledJob<SettleSitePlacementsJob>();
        services.AddScheduledJob<RefoldCareLinkPumpClockSpansJob>();
        services.AddScheduledJob<BackfillAapsPumpModesJob>();
        services.AddScheduledJob<RemoveUnsupportedPumpSuspensionsJob>();
        services.AddScheduledJob<RestoreCutTreatmentOverridesJob>();
        services.AddScheduledJob<Nocturne.API.Services.Uploads.RemoveStoredCredentialsJob>();
        services.AddScoped<IActivityDecomposer, ActivityDecomposer>();
        services.AddScoped<IProfileDecomposer, ProfileDecomposer>();
        services.AddScoped<IRawMmolProfileDetector, RawMmolProfileDetector>();
        services.AddSingleton<RawMmolProfileNotifier>();

        return services;
    }

    /// <summary>
    /// Real-time communication (SignalR), notifications (in-app, push, Loop/OpenAPS),
    /// and the notification resolution background service.
    /// </summary>
    public static IServiceCollection AddRealTimeAndNotifications(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        // SignalR
        // Global hub filters have to be added to HubOptions — SignalR reads HubOptions.HubFilters
        // and never resolves IHubFilter from the container, so a filter registered only in DI never
        // runs. TenantHubFilter is outermost so the invocation scope's ITenantAccessor is populated
        // before anything inside resolves a tenant-scoped service; HubAuthorizationFilter needs none
        // of that itself, since it reads the credential out of HttpContext.Items.
        services.AddSignalR(options =>
        {
            // One call at a time per connection, so the reader and actor an in-band grant records
            // reach every later call and never race one in flight (TenantHubFilter).
            options.MaximumParallelInvocationsPerClient = 1;
            Microsoft.AspNetCore.SignalR.HubOptionsExtensions
                .AddFilter<Nocturne.API.Hubs.TenantHubFilter>(options);
            Microsoft.AspNetCore.SignalR.HubOptionsExtensions
                .AddFilter<Nocturne.API.Hubs.HubAuthorizationFilter>(options);
            Microsoft.AspNetCore.SignalR.HubOptionsExtensions
                .AddFilter<Nocturne.API.Hubs.HubWaitingConnections>(options);
        }).AddJsonProtocol(options =>
            options.PayloadSerializerOptions.Converters.Add(new Nocturne.Core.Models.Serializers.FiniteDoubleConverter()));
        services.AddSingleton<Nocturne.API.Hubs.TenantHubFilter>();
        services.AddSingleton<Nocturne.API.Hubs.HubAuthorizationFilter>();
        services.AddSingleton<Nocturne.API.Hubs.HubWaitingConnections>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<Nocturne.API.Hubs.HubConnectionRevalidator>();
        services.AddHostedService(sp => sp.GetRequiredService<Nocturne.API.Hubs.HubConnectionRevalidator>());
        services.AddScoped<ISignalRBroadcastService, SignalRBroadcastService>();
        services.AddScoped<ISyncProgressReporter, SignalRSyncProgressReporter>();

        services.AddSingleton<RecentWrites>();
        services.AddScoped<OverlappingWrites>();
        services.AddKeyedSingleton<RecentWrites>(typeof(StoredRecordCorrections));
        services.AddKeyedScoped(typeof(StoredRecordCorrections), (sp, key) =>
            ActivatorUtilities.CreateInstance<OverlappingWrites>(sp, sp.GetRequiredKeyedService<RecentWrites>(key)));
        services.AddScoped<StoredRecordCorrections>();
        // Notes of their own: a large upload of entries would push the notes of treatments out.
        services.AddKeyedSingleton<RecentWrites>(typeof(ServedDocuments));
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<ServedDocuments>(
            sp,
            ActivatorUtilities.CreateInstance<OverlappingWrites>(sp, sp.GetRequiredKeyedService<RecentWrites>(typeof(ServedDocuments)))));
        services.AddScoped<IRecordChangeSubscriber, SignalRRecordChangeSubscriber>();
        services.AddScoped<IRecordChangeSubscriber, StateSpanRecordChangeSubscriber>();
        services.AddScoped<IRecordChangeSubscriber, SettledSpanTreatments>();
        services.AddScoped<IRecordChangeSubscriber, TreatmentRecordAnnouncer>();
        services.AddScoped<IRecordChangeSubscriber, LegacyStorageRecordChangeSubscriber>();
        services.AddScoped<IRecordChangeSubscriber, AnnouncementRecordChangeSubscriber>();
        services.AddScoped<IGlucoseReadingBroadcaster, HomeAssistantGlucoseBroadcaster>();

        // Push notifications
        services.AddScoped<INotificationV2Service, NotificationV2Service>();
        services.AddScoped<INotificationV1Service, NotificationV1Service>();
        services.AddSingleton<LegacyAlarmSnoozeStore>();
        services.AddSingleton<HeldAlarms>();
        services.AddSingleton<OverlayAlarmState>();
        services.AddSingleton<LegacyNotificationStore>();
        services.AddSingleton<RefusedKeyLog>();
        services.AddSingleton<RefusedKeyReporter>();
        services.AddScoped<RefusedKeyNotifier>();
        services.AddScoped<IApnsClientFactory, ApnsClientFactory>();
        services.AddHttpClient(
            "dotAPNS",
            client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            }
        );

        // Loop/OpenAPS integration
        services.Configure<LoopConfiguration>(configuration.GetSection("Loop"));
        services.AddSingleton<IConfigureOptions<LoopConfiguration>, LoopLegacyEnvironmentConfiguration>();
        services.AddScoped<ILoopService, LoopService>();
        services.AddScoped<IOpenApsService, OpenApsService>();

        // In-app notifications
        services.AddScoped<IInAppNotificationService, InAppNotificationService>();
        services.AddScoped<INotificationBell, NotificationBell>();
        services.AddScoped<DeviceNotificationText>();
        services.AddScoped<NotificationActionHandlerTable>();
        services.AddScoped<NotificationActionAccess>();
        services.AddScheduledJob<NotificationResolutionJob>();
        services.AddScheduledJob<NotificationCleanupJob>();

        // Notification template registry (singleton -- templates are immutable after startup)
        var templateRegistry = new NotificationTemplateRegistry().AddBuiltInTemplates();
        services.AddSingleton<INotificationTemplateRegistry>(templateRegistry);

        // Client device registry (Prelude/Companion actuation targets)
        services.AddScoped<
            Nocturne.Core.Contracts.ClientDevices.IClientDeviceService,
            Nocturne.API.Services.ClientDevices.ClientDeviceService>();

        services.Configure<AppPushOptions>(configuration.GetSection(AppPushOptions.SectionName));
        services.AddScoped<AppPushTokens>();
        services.AddScoped<GrantAccess>();
        services.AddPushService();
        services.AddSingleton<AppPushRequests>();
        services.AddHostedService(sp => sp.GetRequiredService<AppPushRequests>());
        services.AddScoped<IRecordChangeSubscriber, AppPushSubscriber>();
        services.AddScheduledJob<WidgetPushJob>();
        services.AddScheduledJob<LiveActivityPushJob>();

        // Notification action handlers (scoped -- they may depend on scoped services)
        services.AddScoped<INotificationActionHandler, MealMatchActionHandler>();

        return services;
    }

    /// <summary>
    /// Every alert and tracker host service: the alert engine and its orchestration, delivery
    /// providers, trackers, device health monitoring, compression low detection, and the
    /// notifiers (SignalR, webhook). <c>IAlertRepository</c> is registered by Infrastructure.
    /// </summary>
    public static IServiceCollection AddAlertingAndMonitoring(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        // Compression low detection
        services.AddScoped<ICompressionLowNightWindowResolver, CompressionLowNightWindowResolver>();
        services.AddScoped<ICompressionLowService, CompressionLowService>();
        services.AddSingleton<CompressionLowDetectionService>();
        services.AddScoped<ICompressionLowDetectionService, CompressionLowDetection>();
        services.AddScheduledJob<CompressionLowDetectionJob>();

        services.Configure<WebhookDeliveryOptions>(
            configuration.GetSection(WebhookDeliveryOptions.SectionName));
        services.AddScoped<WebhookRequestSender>();

        //  Webhook targets are supplied by whoever is signed in. Nothing re-checks a hop here, so
        // redirects are off outright rather than followed by a guard — a target answering 307 with
        // http://169.254.169.254/ or an internal service name would otherwise be fetched from
        // inside the deployment network.
        // This holds for both NotLinkLocal and PubliclyRoutable policies
        services.AddAlertDeliveryClient(WebhookRequestSender.HttpClientName)
            .ShowInTelemetry(ConnectorAddress.OriginOf)
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectCallback = new PinnedConnector(
                    sp.GetRequiredService<IOptions<WebhookDeliveryOptions>>().Value.AddressPolicy)
                    .ConnectAsync,
            });

        // The excursion tracker's per-rule serialisation gate is a singleton: the sweep and the
        // per-reading path evaluate the same rule from different scopes.
        services.AddSingleton<AlertRuleEvaluationGate>();
        services.AddScoped<AlertRuleRearm>();
        services.AddScoped<AlertRuleRetirement>();

        services.AddAlertEvaluationEngine();

        // Alert engine core
        services.Configure<AlertEvaluationOptions>(
            configuration.GetSection(AlertEvaluationOptions.SectionName));
        services.AddScoped<IReservoirEstimationService, ReservoirEstimationService>();
        // Bundles the enricher's data-source dependencies; resolved positionally from DI.
        services.AddScoped<SensorContextEnricherDependencies>();
        services.AddScoped<IDoNotDisturbNow, DoNotDisturbNow>();
        services.AddScoped<ISensorContextEnricher, SensorContextEnricher>();
        services.AddScoped<IAlertOrchestrator, AlertOrchestrator>();
        services.AddScoped<IUnevaluableRuleNotice, UnevaluableRuleNotice>();
        services.AddScoped<IHeldRuleNotice, HeldRuleNotice>();
        services.AddScoped<IClockAnomalyNotice, ClockAnomalyNotice>();
        services.AddSingleton<ClockAnomalyNoticeLog>();
        services.AddScoped<IAlertChannelNotice, AlertChannelNotice>();
        services.AddSingleton<AlertChannelNoticeLog>();
        services.AddScoped<IAlertDeliveryService, AlertDeliveryService>();
        services.AddScoped<IRelayFallbackChannels, RelayFallbackChannels>();
        services.AddSingleton<RelayDeliveryWatch>();
        services.AddScoped<IAlertAcknowledgementService, AlertAcknowledgementService>();
        services.AddScoped<AlertReceiptService>();
        services.AddScoped<AlertShowingService>();
        services.AddScoped<OpenAlertReader>();
        services.AddScoped<FollowReader>();
        services.AddScoped<IClockAlertActions, ClockAlertActions>();
        services.AddScoped<IAlertSnoozeService, AlertSnoozeService>();
        services.AddScoped<AlertRenotifier>();
        services.AddScoped<IAlertSupersessionReader, AlertSupersessionReader>();
        services.AddScoped<IAlertSupersessionCheck, AlertSupersessionCheck>();
        services.AddScoped<IAlertRepeatCheck, AlertRepeatCheck>();
        services.AddScoped<IMutedAlertCheck, MutedAlertCheck>();
        services.AddScoped<IChatRetryCheck, ChatRetryCheck>();
        services.AddScoped<IExcursionResolutionHandler, ExcursionResolutionHandler>();
        services.AddScoped<IWebhookFollowUps, WebhookFollowUps>();
        services.AddScoped<IExcursionOpenedHandler, ExcursionOpenedHandler>();
        services.AddScoped<IAcknowledgementEndedHandler, AcknowledgementEndedHandler>();
        services.AddScoped<IEngineAlarmRelay, EngineAlarmRelay>();
        services.AddScoped<IAlarmAckHandler, AlarmAckHandler>();
        services.AddScoped<IAlertReferenceService, AlertReferenceService>();
        services.AddScoped<IAlertReplayService, AlertReplayService>();
        services.AddScoped<ImportedHistory>();
        // Scope-class classification (scoped Do Not Disturb, ADR 0004): stateless over
        // the static native engine, so a singleton. Backfilled once per tenant.
        services.AddSingleton<IRuleScopeClassifier, RuleScopeClassifier>();
        services.AddScheduledJob<RuleScopeClassBackfillJob>();
        services.AddScheduledJob<AlarmReraiseMoveJob>();
        services.AddSingleton<IAlertRuleConditionValidator, AlertRuleConditionValidator>();
        services.AddHostedService<AlertRuleConditionAuditService>();

        // Delivery providers
        services.AddScoped<Nocturne.API.Services.Alerts.Providers.InAppProvider>();
        services.AddScoped<Nocturne.API.Services.Alerts.Providers.WebhookProvider>();
        services.AddScoped<Nocturne.API.Services.Alerts.Providers.ChatBotProvider>();
        services.AddScoped<Nocturne.API.Services.Alerts.Providers.HomeAssistantProvider>();
        services.AddSingleton<Nocturne.API.Hubs.HomeAssistantConnections>();
        services.AddSingleton<Nocturne.API.Hubs.ClientDeviceConnections>();
        services.AddScoped<Nocturne.API.Services.Alerts.Providers.DeviceActionProvider>();
        services.AddAlertDeliveryClient(Nocturne.API.Services.Alerts.Providers.ChatBotProvider.HttpClientName);

        // Chat identity
        services.AddScoped<Nocturne.API.Services.Chat.ChatDisplays>();
        services.AddScoped<Nocturne.API.Services.Chat.ChatIdentityService>();
        services.AddScoped<Nocturne.API.Services.Chat.ChatIdentityDirectoryService>();
        services.AddScoped<Nocturne.API.Services.Chat.ChatIdentityPendingLinkService>();
        services.AddHostedService<Nocturne.API.Services.Chat.ChatIdentityPendingLinkCleanupService>();

        // Bot health tracking
        services.AddSingleton<BotHealthService>();

        // Setup hub and notification wiring for alerts
        services.AddScoped<AlertDeliveryCheck>();
        services.AddScoped<ISetupHubItem, AlertsItem>();
        services.AddScoped<AlertSetupService>();
        services.AddScoped<INotificationActionHandler, AlertActionHandler>();
        services.AddScoped<ICanonicalAlertEvaluator, CanonicalAlertEvaluator>();
        services.AddSingleton<AlertEvaluationWatermark>();
        services.AddSingleton<AlertRuleDecisions>();
        services.AddSingleton<AlertFactEvaluationScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<AlertFactEvaluationScheduler>());
        services.AddScoped<IRecordChangeSubscriber, AlertFactsChangedSubscriber>();

        // Trackers. The trigger is the IDeviceEventReactor adapter rather than a service any
        // caller invokes: it runs from the V4 device-event write chokepoint, which is what makes a
        // connector-ingested site change advance a tracker the same way a hand-entered one does.
        services.AddScoped<IDeviceEventReactor, TrackerTriggerService>();
        services.AddScoped<TrackerDeviceEventWriter>();
        services.AddScoped<ITrackerService, TrackerService>();
        // Tracker notifications ride the alert engine: thresholds are synthesised into
        // managed tracker_age alert rules, backfilled daily (TrackerAlertRuleBackfillJob).
        services.AddScoped<ITrackerAlertRuleSyncService, TrackerAlertRuleSyncService>();
        services.AddScheduledJob<TrackerAlertRuleBackfillJob>();
        services.AddScoped<ConsumableTrackerWriter>();
        services.AddScoped<IDeviceTrackerProvisioner, DeviceTrackerProvisioner>();

        services.AddScheduledJob<AlertSweepJob>();
        services.AddScheduledJob<DeduplicationReconciliationJob>();
        services.AddScheduledJob<DuplicateFlagAuditJob>();
        services.AddScheduledJob<DeduplicationRunJob>();
        services.AddScheduledJob<RelayPrimaryRepickJob>();
        services.AddScheduledJob<StoredDoseMergeJob>();
        services.AddScheduledJob<GlucoseStreamRecomputeJob>();
        // Stryker disable once Statement : only ScheduledJobRegistrationTests resolves the registrations, an integration test Stryker.NET does not run
        services.AddScheduledJob<GlucoseStreamRequestedRecomputeJob>();
        // Stryker disable once Statement : only ScheduledJobRegistrationTests resolves the registrations, an integration test Stryker.NET does not run
        services.AddScheduledJob<GlucoseStreamRepairRecomputeJob>();
        // Stryker disable once Statement : only ScheduledJobRegistrationTests resolves the registrations, an integration test Stryker.NET does not run
        services.AddScheduledJob<PatientDeviceHistoryJob>();

        return services;
    }

    /// <summary>
    /// Data source connectors, deduplication, secret encryption,
    /// connector sync, and demo service health monitoring.
    /// </summary>
    public static IServiceCollection AddConnectorInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        services.AddScoped<IDataSourceService, DataSourceService>();
        services.AddScoped<IConnectionService, ConnectionService>();
        services.AddScoped<ILatestRecordsService, LatestRecordsService>();
        services.AddSingleton<ISecretEncryptionService, SecretEncryptionService>();
        services.AddScoped<IConnectorConfigurationService, ConnectorConfigurationService>();
        services.AddScoped<IConnectorConfigurationGuard>(sp =>
            (ConnectorConfigurationService)sp.GetRequiredService<IConnectorConfigurationService>());
        services.AddConnectorConfigurationView();
        services.AddScheduledJob<ConnectorAddressBackfillJob>();
        services.AddScoped<IConnectorStateStore, ConnectorStateStore>();
        services.AddScoped<ConnectorSignInHold>();
        services.AddScoped<PlatformSettingsService>();
        services.AddScoped<IConnectorSyncService, ConnectorSyncService>();
        services.AddScoped<IConnectorCursorResetService, ConnectorCursorResetService>();
        services.AddScoped<MutationAuditHorizon>();
        services.AddScoped<TandemRedate>();
        services.TryAddScoped<ConnectorConfigurationLoader<GlookoConnectorConfiguration>>();
        services.AddScoped<IGlookoModeChange, GlookoModeChange>();
        services.AddScoped<TandemSnapshotDedupe>();
        // One process-wide gate shared by every connector caller, so a manual sync and the
        // scheduled poller agree on which (tenant, connector) keys are in flight.
        services.TryAddSingleton<TenantRunGuard>();
        services.TryAddSingleton<ConnectorResponseCaptureStore>();
        // Singleton: holds the resets this process is running, so a cancel request stops one at once.
        services.AddSingleton<IConnectorCursorResetJobService, ConnectorCursorResetJobService>();
        // Stryker disable once Statement : only ScheduledJobRegistrationTests resolves the registrations, an integration test Stryker.NET does not run
        services.AddScheduledJob<ConnectorCursorResetJob>();
        services.AddScoped<ITimezoneRecorrectionService, TimezoneRecorrectionService>();
        // Stryker disable once Statement : as above
        services.AddScheduledJob<TimezoneRecorrectionJob>();

        // Connector runtime
        services.AddBaseConnectorServices();
        services.AddScoped<PublishSkipTally>();
        services.AddScoped<IHeldByAnotherSourceTally>(sp => sp.GetRequiredService<PublishSkipTally>());
        services.AddScoped<WithdrawnReadings>();
        services.AddScoped<IGlucosePublisher, GlucosePublisher>();
        services.AddScoped<ITreatmentPublisher, TreatmentPublisher>();
        services.AddScoped<IDevicePublisher, DevicePublisher>();
        services.AddScoped<IMetadataPublisher, MetadataPublisher>();
        services.AddScoped<ICopiedRecords, CopiedRecords>();
        services.AddScoped<ConnectorUnreadRecords>();
        services.AddScoped<IUnreadRecordKeeper>(sp => sp.GetRequiredService<ConnectorUnreadRecords>());
        services.AddScoped<IConnectorUnreadRecords>(sp => sp.GetRequiredService<ConnectorUnreadRecords>());
        services.AddScoped<IConnectorPublisher, InProcessConnectorPublisher>();
        services.AddConnectors(
            configuration,
            pollingService: typeof(ConnectorBackgroundService<,>)
        );
        services.AddOverlappedWriteBack();
        services.AddSingleton(ConnectorSyncBudget.FromConfiguration(configuration, out var refused));
        services.AddRefusedConnectorSettings(refused);
        services.AddHostedService<ConnectorRealtimeSupervisor>();
        // IMeterFactory comes from the host; AddMetrics keeps the registration self-sufficient for a
        // host that has not enabled the OpenTelemetry metrics pipeline.
        services.AddMetrics();
        services.AddSingleton<ConnectorSyncMetrics>();
        services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddMeter(ConnectorSyncMetrics.MeterName));
        services.AddSingleton<ConnectorPollerNudge>();
        services.AddConnectorCacheInvalidator<ConnectorPollerNudge>();

        // Demo service health monitor
        services.AddHttpClient("DemoServiceHealth");
        services.AddHostedService<DemoServiceHealthMonitor>();

        return services;
    }

    /// <summary>
    /// Registers the <see cref="Nocturne.Core.Contracts.Alerts.IAlertEvaluationEngine"/>,
    /// <see cref="IExcursionTracker"/> and <see cref="Nocturne.Core.Contracts.Alerts.IAlertReplayEngine"/>
    /// seams over the nocturne_alerts native library, plus the singleton
    /// <see cref="Nocturne.API.Services.Alerts.Engines.AlertEngineNativeLibrary"/>, which Program
    /// resolves at startup so a library that fails its probe stops the host before it serves traffic.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="nativeProbe">
    /// Native-library probe override for tests; defaults to
    /// <see cref="Nocturne.Core.Alerts.Native.AlertsInterop.Probe"/>.
    /// </param>
    public static IServiceCollection AddAlertEvaluationEngine(
        this IServiceCollection services,
        Func<Nocturne.Core.Alerts.Native.NativeProbeResult>? nativeProbe = null)
    {
        services.AddMetrics();
        services.AddSingleton<Nocturne.API.Services.Alerts.Engines.AlertEngineErrors>();
        services.AddSingleton<Nocturne.API.Services.Alerts.Engines.ConditionVersionLog>();
        services.AddSingleton<Nocturne.API.Services.Alerts.Engines.NotTrueRecordingFloor>();
        services.AddSingleton<ExcursionLifecycle>();
        services.ConfigureOpenTelemetryMeterProvider(metrics =>
            metrics.AddMeter(Nocturne.API.Services.Alerts.Engines.AlertEngineErrors.MeterName));
        services.AddHealthChecks()
            .AddCheck<Nocturne.API.Services.Alerts.Engines.AlertEngineHealthCheck>("alert-engine");

        services.AddSingleton(sp => Nocturne.API.Services.Alerts.Engines.AlertEngineNativeLibrary.Load(
            nativeProbe ?? Nocturne.Core.Alerts.Native.AlertsInterop.Probe,
            sp.GetRequiredService<ILoggerFactory>()
                .CreateLogger(typeof(Nocturne.API.Services.Alerts.Engines.AlertEngineNativeLibrary).FullName!)));

        services.AddScoped<IExcursionTracker>(sp => new ExcursionTracker(
            sp.GetRequiredService<Nocturne.Core.Contracts.Repositories.IAlertTrackerRepository>(),
            sp.GetRequiredService<AlertRuleEvaluationGate>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ExcursionTracker>>(),
            new Nocturne.API.Services.Alerts.Engines.RustExcursionDecider(
                sp.GetRequiredService<Nocturne.API.Services.Alerts.Engines.AlertEngineErrors>())));
        services.AddSingleton<Nocturne.Core.Contracts.Alerts.IAlertReplayEngine,
            Nocturne.API.Services.Alerts.Engines.RustAlertReplayEngine>();
        services.AddScoped<Nocturne.Core.Contracts.Alerts.IAlertEvaluationEngine,
            Nocturne.API.Services.Alerts.Engines.RustBackedAlertEngine>();

        return services;
    }

    /// <summary>
    /// Migration job service and startup migration check.
    /// </summary>
    public static IServiceCollection AddMigrationServices(this IServiceCollection services)
    {
        services.AddSingleton<
            Nocturne.API.Services.Migration.IMigrationJobService,
            Nocturne.API.Services.Migration.MigrationJobService
        >();
        services.AddScheduledJob<Nocturne.API.Services.Migration.MigrationRunJob>();
        services.AddHostedService<Nocturne.API.Services.Migration.MigrationStartupService>();

        // The Nightscout to migrate from is a tenant-admin-supplied URL, the same shape as a
        // connector base URL, so it takes the connector client. That also puts redirects under the
        // guard, which drops the tenant's api-secret when a hop crosses origin. .NET's own redirect
        // handling strips Authorization but not api-secret.
        services.AddHttpClient(Nocturne.API.Services.Migration.MigrationJobService.HttpClientName)
            .ConfigureConnectorClient(
                baseUrl: null, userAgent: "Nocturne-Migration/1.0", maxResponseBytes: 256 * 1024 * 1024)
            .KeepNightscoutPathOutOfTelemetry();

        return services;
    }
}
