using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// A Glooko sync driven end to end against fake endpoints: an authenticated session, both fetch
/// paths' endpoints, and a service that intercepts every publish instead of reaching a publisher.
/// </summary>
internal static class GlookoSyncHarness
{
    public const string PatientCode = "eu-west-1-indigo-killdeer-4650";

    /// <summary>Where a full walk from <paramref name="now"/> starts, read from the registration's declared reach.</summary>
    public static DateTime DeclaredFullWalkStart(DateTime now) =>
        ConnectorRegistrationAttribute.DeclaredOn(typeof(GlookoConnectorConfiguration)).HistoryReach.StartFrom(now)!.Value;

    public static GlookoConnectorConfiguration Config(bool useV3Api) => new()
    {
        ConnectSource = ConnectSource.Glooko,
        Email = "user@example.com",
        Password = "secret",
        Server = GlookoConstants.RegionEU,
        UseV3Api = useV3Api,
    };

    /// <summary>A metadata publisher whose store has no food linked to a carb intake.</summary>
    public static Mock<IMetadataPublisher> MetadataWithNoFoodLinks()
    {
        var metadata = new Mock<IMetadataPublisher>();
        metadata
            .Setup(m => m.GetLinkedCarbIntakesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string?>());
        return metadata;
    }

    public static RecordingGlookoConnectorService Service(
        GlookoEndpointHandler handler,
        PublishKind? rejected = null,
        IConnectorPublisher? publisher = null,
        StaticGlookoTokenProvider? tokenProvider = null,
        IConnectorStateStore? state = null,
        TimeProvider? clock = null,
        TimeSpan? endpointPause = null,
        IMealMatchLinker? mealMatchLinker = null,
        ILogger<GlookoConnectorService>? logger = null) =>
        new(new HttpClient(handler), tokenProvider ?? new StaticGlookoTokenProvider(clock), rejected, publisher,
            state, clock, endpointPause ?? TimeSpan.Zero, mealMatchLinker, logger);
}

/// <summary>How Glooko answers a request whose session has expired.</summary>
public enum ExpiredSessionAnswer
{
    /// <summary>A 200 carrying the sign-in page the redirect lands on.</summary>
    SignInPage,

    /// <summary><see cref="SignInPage"/> that begins with a byte order mark.</summary>
    SignInPageWithMark,

    /// <summary><see cref="SignInPage"/> without a content type.</summary>
    SignInPageWithoutType,

    /// <summary>A 401.</summary>
    Unauthorized,
}

/// <summary>
/// The publishes a Glooko sync reaches. System events have no <see cref="SyncDataType"/> of their
/// own and profile state spans share the state-span publish, so both are named separately here.
/// </summary>
public enum PublishKind
{
    StateSpans,
    ProfileActivations,
    TempBasals,
    DeviceEvents,
    SystemEvents,
    Profiles,
}

/// <summary>
/// Accepts the publishes a Glooko sync reaches in <see cref="PublishKind"/> except the one under
/// test, and records which were reached. Every other publisher member goes to the publisher the
/// test supplied, or answers with the default of its return type when none was.
/// </summary>
internal sealed class RecordingGlookoConnectorService : GlookoConnectorService
{
    public RecordingGlookoConnectorService(
        HttpClient httpClient, GlookoAuthTokenProvider tokenProvider, PublishKind? rejected,
        IConnectorPublisher? publisher = null, IConnectorStateStore? state = null,
        TimeProvider? clock = null, TimeSpan endpointPause = default,
        IMealMatchLinker? mealMatchLinker = null,
        ILogger<GlookoConnectorService>? logger = null)
        : this(httpClient, tokenProvider, new InterceptingPublisher(publisher, rejected, state), clock,
            endpointPause, mealMatchLinker, logger)
    {
    }

    private RecordingGlookoConnectorService(
        HttpClient httpClient, GlookoAuthTokenProvider tokenProvider, InterceptingPublisher publisher,
        TimeProvider? clock, TimeSpan endpointPause,
        IMealMatchLinker? mealMatchLinker, ILogger<GlookoConnectorService>? logger)
        : base(
            httpClient,
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            logger ?? NullLogger<GlookoConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            tokenProvider,
            clock ?? TimeProvider.System,
            publisher,
            mealMatchLinker: mealMatchLinker,
            endpointPause: endpointPause)
    {
        Published = publisher.Published;
    }

    public List<PublishKind> Published { get; }
}

/// <summary>
/// Stands in for the tenant's publisher, recording the publishes <see cref="PublishKind"/> names.
/// Its state store is the one the test supplied, else the inner publisher's, else an empty one.
/// </summary>
internal sealed class InterceptingPublisher(
    IConnectorPublisher? inner, PublishKind? rejected, IConnectorStateStore? state = null) : IConnectorPublisher
{
    private static readonly Dictionary<string, PublishKind> Kinds = new()
    {
        [nameof(IMetadataPublisher.PublishStateSpansAsync)] = PublishKind.StateSpans,
        [nameof(IMetadataPublisher.PublishProfileActivationsAsync)] = PublishKind.ProfileActivations,
        [nameof(ITreatmentPublisher.PublishTempBasalsAsync)] = PublishKind.TempBasals,
        [nameof(IDevicePublisher.PublishDeviceEventsAsync)] = PublishKind.DeviceEvents,
        [nameof(IMetadataPublisher.PublishSystemEventsAsync)] = PublishKind.SystemEvents,
        [nameof(IMetadataPublisher.PublishProfilesAsync)] = PublishKind.Profiles,
    };

    public List<PublishKind> Published { get; } = [];

    public bool IsAvailable => inner?.IsAvailable ?? true;

    public IGlucosePublisher Glucose => Wrap(inner?.Glucose);

    public ITreatmentPublisher Treatments => Wrap(inner?.Treatments);

    public IDevicePublisher Device => Wrap(inner?.Device);

    public IMetadataPublisher Metadata => Wrap(inner?.Metadata);

    public ICopiedRecords Copied => Wrap(inner?.Copied);

    public IConnectorStateStore State { get; } = state ?? inner?.State ?? new InMemoryConnectorStateStore();

    public IUnreadRecordKeeper Unread { get; } = inner?.Unread ?? new InMemoryUnreadRecordKeeper();

    public int SkippedDeleted => inner?.SkippedDeleted ?? 0;

    public int Refused => inner?.Refused ?? 0;

    public int HeldByAnotherSource => inner?.HeldByAnotherSource ?? 0;

    private T Wrap<T>(T? target) where T : class
    {
        var proxy = DispatchProxy.Create<T, Interceptor<T>>();
        var interceptor = (Interceptor<T>)(object)proxy;
        interceptor.Target = target;
        interceptor.Owner = this;
        return proxy;
    }

    private Task<bool> Record(PublishKind kind)
    {
        lock (Published) Published.Add(kind);
        return Task.FromResult(kind != rejected);
    }

    public class Interceptor<T> : DispatchProxy where T : class
    {
        public T? Target { get; set; }

        public InterceptingPublisher Owner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name is { } name && Kinds.TryGetValue(name, out var kind))
                return Owner.Record(kind);
            if (Target is not null)
                return targetMethod.Invoke(Target, args);

            var returned = targetMethod.ReturnType;
            if (returned.IsGenericType && returned.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = returned.GetGenericArguments()[0];
                var value = inner.IsValueType ? Activator.CreateInstance(inner) : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [value]);
            }

            return returned == typeof(Task) ? Task.CompletedTask
                : returned.IsValueType && returned != typeof(void) ? Activator.CreateInstance(returned)
                : null;
        }
    }
}

/// <summary>
/// Issues a fixed session cookie and patient code, standing in for a completed Glooko login, or
/// refuses every sign-in when built to.
/// </summary>
internal sealed class StaticGlookoTokenProvider : GlookoAuthTokenProvider
{
    /// <summary>How many logins the sync has driven; a second one is a re-authentication.</summary>
    public int AcquireCount { get; private set; }

    /// <summary>The session cookie the <paramref name="login"/>th login (from one) issues.</summary>
    public static string CookieFor(int login) => $"_logbook-web_session=sess{login}";

    private readonly TimeProvider _clock;
    private readonly bool _refuses;
    private readonly string? _region;
    private readonly bool _withoutPatient;

    /// <param name="region">The region the session records it signed in on; null records none.</param>
    /// <param name="withoutPatient">Whether the session records no patient code.</param>
    public StaticGlookoTokenProvider(
        TimeProvider? clock = null, bool refuses = false, string? region = null, bool withoutPatient = false)
        : base(
            new HttpClient(),
            new ConnectorTokenCache(clock ?? TimeProvider.System),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            ResolvedTenant.Accessor(),
            NullLogger<GlookoAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            clock ?? TimeProvider.System)
    {
        _clock = clock ?? TimeProvider.System;
        _refuses = refuses;
        _region = region;
        _withoutPatient = withoutPatient;
    }

    protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        GlookoConnectorConfiguration config, CancellationToken cancellationToken)
    {
        AcquireCount++;
        if (_refuses)
        {
            RecordSignInRefused(ConnectorSyncReason.SignInCredentialsRefused);
            return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
                (null, _clock.GetUtcNow().UtcDateTime, null));
        }

        var cookie = CookieFor(AcquireCount);
        var userData = JsonSerializer.Serialize(
            new GlookoUserData { User = new GlookoUserLogin { GlookoCode = GlookoSyncHarness.PatientCode } });

        var metadata = new Dictionary<string, string> { ["SessionCookie"] = cookie };
        if (!_withoutPatient)
            metadata["UserData"] = userData;
        if (_region is not null)
            metadata[RegionMetadataKey] = _region;

        return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
            (cookie, _clock.GetUtcNow().UtcDateTime.AddHours(1), metadata));
    }
}

/// <summary>
/// Serves both fetch paths: the V3 graph plus the V2 pump endpoints, each carrying the same number
/// of suspended basals and temporary basals so the two modes publish the same record types. Device
/// settings are shared — the profile block runs in both modes — and carry no date window.
/// </summary>
/// <param name="recordsPerWindow">
///     How many of each record type a request window carries, by the order in which the sync first
///     asks for that window. Defaults to one per window.
/// </param>
/// <param name="failingPaths">
///     Endpoint paths that answer <paramref name="failingStatus"/> however often they are asked, standing in for a Glooko
///     endpoint that is down while the rest of the account still serves.
/// </param>
/// <param name="forbiddenPaths">
///     Endpoint paths that answer 403 <c>data_cant_view</c>, standing in for a patient code Glooko no
///     longer authorizes.
/// </param>
/// <param name="malformedPaths">
///     Endpoint paths that answer 200 with a well-formed envelope whose every record array is a bare
///     number, so the response arrives and only the record mapping fails.
/// </param>
/// <param name="failingStatus">What <paramref name="failingPaths"/> answer.</param>
/// <param name="recoversAfterForbidden">
///     Whether every broken path starts serving normally once a 403 has been issued — the account
///     state a re-authentication repairs, and what tells a retried pass apart from the first.
/// </param>
/// <param name="expiredFirstSession">
///     How Glooko answers a request carrying the first login's cookie, standing in for a session that
///     expired while it was cached. Null serves it like any other.
/// </param>
/// <param name="withHistoryMeals">
///     Whether the histories endpoint carries one meal (one food, 30g of carbs), which is what
///     switches on the V3 path's meal carbs and food entries.
/// </param>
/// <param name="withBolusAndGlucose">
///     Whether each window carries one normal bolus with carbs and one CGM reading, on the V3 graph
///     and on the V2 endpoints alike.
/// </param>
/// <param name="withGuidlessFoods">
///     Whether the foods carry no Glooko guid: the V2 foods, and the food of the V3 history meal,
///     whose name ends in a space, so its entry id is stored trimmed.
/// </param>
/// <param name="v2BolusInsulin">The <c>insulinDelivered</c> of each V2 bolus, as JSON.</param>
/// <param name="v3BolusAmounts">
///     The amounts in the <c>data</c> of each V3 bolus, as JSON properties. Its <c>y</c> is always 2.5.
/// </param>
/// <param name="v3PenAmounts">
///     The amounts of one pen basal and one pen bolus per window on the V3 graph, as JSON properties. Null sends no
///     pen doses.
/// </param>
/// <param name="withEveryBolusSeries">
///     Whether the V3 graph also carries the other two bolus series, empty, as an answer that holds every bolus does.
/// </param>
/// <param name="tempBasalRate">
///     The rate of each temporary basal, as JSON. Null gives the V2 ones a rate and sends no V3 ones.
/// </param>
/// <param name="hoursIntoWindow">How many hours later in its window each record lies.</param>
/// <param name="foodCarbs">The carbs of each food, as JSON: the V2 foods, and the food of the V3 history meal.</param>
/// <param name="mealCarbs">The total of the V3 history meal, as JSON.</param>
internal sealed class GlookoEndpointHandler(
    Func<int, int>? recordsPerWindow = null,
    IReadOnlyCollection<string>? failingPaths = null,
    IReadOnlyCollection<string>? forbiddenPaths = null,
    IReadOnlyCollection<string>? malformedPaths = null,
    bool recoversAfterForbidden = false,
    HttpStatusCode failingStatus = HttpStatusCode.InternalServerError,
    bool withHistoryMeals = false,
    ExpiredSessionAnswer? expiredFirstSession = null,
    bool withBolusAndGlucose = false,
    bool withGuidlessFoods = false,
    bool withoutLgsPlgs = false,
    string foodCarbs = "30.0",
    string mealCarbs = "30.0",
    string v2BolusInsulin = "2.5",
    string v3BolusAmounts = "\"deliveredUnits\":2.5",
    string? v3PenAmounts = null,
    bool withEveryBolusSeries = false,
    string? tempBasalRate = null,
    int hoursIntoWindow = 0) : HttpMessageHandler
{
    private readonly Func<int, int> _recordsPerWindow = recordsPerWindow ?? (_ => 1);
    private readonly List<(string Start, string End)> _windows = [];
    private readonly List<string> _requested = [];
    private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private bool _forbiddenIssued;
    private int _expiredRequests;

    /// <summary>How many requests were answered as an expired session.</summary>
    public int ExpiredRequests
    {
        get { lock (_gate) return _expiredRequests; }
    }

    private const string DeviceSettingsTimestamp = "2026-01-10T00:00:00Z";

    /// <summary>How many distinct date windows the sync has asked for.</summary>
    public int WindowCount
    {
        get { lock (_gate) return _windows.Count; }
    }

    /// <summary>The date windows asked for, in the order the sync first asked for them.</summary>
    public IReadOnlyList<(string Start, string End)> Windows
    {
        get { lock (_gate) return [.. _windows]; }
    }

    /// <summary>Where the first window starts, without the margin the V3 route reads before it.</summary>
    public DateTime FirstWindowStart(bool useV3Api = true) =>
        DateTime.Parse(Windows[0].Start, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal)
        + (useV3Api ? Nocturne.Connectors.Glooko.Mappers.GlookoGraphCarbs.Margin : TimeSpan.Zero);

    /// <summary>The hosts every request went to.</summary>
    public IReadOnlyCollection<string> Hosts
    {
        get { lock (_gate) return [.. _hosts]; }
    }

    /// <summary>How many times an endpoint was asked, over every date window and sync pass.</summary>
    public int RequestsFor(string endpoint)
    {
        lock (_gate) return _requested.Count(path => Matches(path, endpoint));
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.PathAndQuery ?? string.Empty;

        bool healed;
        lock (_gate)
        {
            _requested.Add(path);
            _hosts.Add(request.RequestUri?.Host ?? string.Empty);
            healed = recoversAfterForbidden && _forbiddenIssued;
        }

        if (expiredFirstSession is { } answer
            && request.Headers.TryGetValues("Cookie", out var cookies)
            && cookies.Contains(StaticGlookoTokenProvider.CookieFor(1)))
        {
            lock (_gate) _expiredRequests++;
            if (answer == ExpiredSessionAnswer.Unauthorized)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

            var page = new StringContent(
                (answer == ExpiredSessionAnswer.SignInPageWithMark ? "\uFEFF" : "")
                + "<!DOCTYPE html><html><head><title>Sign in | Glooko</title></head><body></body></html>",
                Encoding.UTF8, "text/html");
            if (answer == ExpiredSessionAnswer.SignInPageWithoutType)
                page.Headers.ContentType = null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = page });
        }

        if (!healed && forbiddenPaths?.Any(forbidden => Matches(path, forbidden)) == true)
        {
            lock (_gate) _forbiddenIssued = true;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(
                    "{\"status\":403,\"code\":\"data_cant_view\",\"message\":\"user is not authorized to view data\"}",
                    Encoding.UTF8, "application/json"),
            });
        }

        if (!healed && failingPaths?.Any(failing => Matches(path, failing)) == true)
            return Task.FromResult(new HttpResponseMessage(failingStatus));

        if (!healed && malformedPaths?.Any(malformed => Matches(path, malformed)) == true)
            return Json(MalformedPayload);

        if (Matches(path, GlookoConstants.V3UsersPath))
            return Json("{\"currentUser\":{\"meterUnits\":\"mgdl\",\"timezone\":\"Australia/Sydney\"}}");

        if (Matches(path, GlookoConstants.V3DeviceSettingsPath))
            return Json(DeviceSettingsPayload());

        if (Matches(path, GlookoConstants.V3HistoriesPath))
            return Json(withHistoryMeals
                ? withGuidlessFoods ? GuidlessHistoryMealsPayload : HistoryMealsPayload(foodCarbs, mealCarbs)
                : "{\"histories\":[]}");

        var window = ResolveWindow(request.RequestUri?.Query ?? string.Empty);

        if (Matches(path, GlookoConstants.V3GraphDataPath))
            return Json(GraphPayload(window, withBolusAndGlucose, withoutLgsPlgs, v3BolusAmounts, v3PenAmounts, withEveryBolusSeries, tempBasalRate));

        if (Matches(path, GlookoConstants.SuspendBasalsPath))
            return Json(Records("suspendBasals", window,
                at => $"{{\"timestamp\":\"{Iso(at)}\",\"duration\":1800}}"));

        if (Matches(path, GlookoConstants.TemporaryBasalsPath))
            return Json(Records("temporaryBasals", window,
                at => $"{{\"timestamp\":\"{Iso(at)}\",\"duration\":1800,\"rate\":{tempBasalRate ?? "0.5"}}}"));

        if (Matches(path, GlookoConstants.ScheduledBasalsPath))
            return Json("{\"scheduledBasals\":[]}");

        if (Matches(path, GlookoConstants.NormalBolusesPath))
            return Json(withBolusAndGlucose
                ? Records("normalBoluses", window,
                    at => $"{{\"timestamp\":\"{Iso(at)}\",\"insulinDelivered\":{v2BolusInsulin},\"carbsInput\":30.0}}")
                : "{\"normalBoluses\":[]}");

        if (Matches(path, GlookoConstants.CgmReadingsPath))
            return Json(withBolusAndGlucose
                ? Records("readings", window,
                    at => $"{{\"display_time\":\"{Iso(at)}\",\"bg_value\":12000.0}}")
                : "{\"readings\":[]}");

        if (Matches(path, GlookoConstants.FoodsPath))
            return Json(Records("foods", window with { Records = 1 },
                at => $"{{{(withGuidlessFoods ? string.Empty : $"\"guid\":\"food_{at.Ticks}\",")}\"timestamp\":\"{Iso(at)}\",\"carbs\":{foodCarbs},\"name\":\"Toast\"}}"));

        // MeterReadingsPath is a prefix of the CGM path's parent, so it is matched last.
        if (Matches(path, GlookoConstants.MeterReadingsPath))
            return Json("{\"readings\":[]}");

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>The time an hour before the first record of a request, and how many records of each type it should carry.</summary>
    private readonly record struct Window(DateTime Start, int Records);

    private Window ResolveWindow(string query)
    {
        var startDate = QueryValue(query, "startDate") ?? string.Empty;
        var endDate = QueryValue(query, "endDate") ?? string.Empty;
        var start = DateTime.TryParse(startDate, null, System.Globalization.DateTimeStyles.AdjustToUniversal
            | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTime.UtcNow;

        int ordinal;
        lock (_gate)
        {
            ordinal = _windows.FindIndex(window => window.Start == startDate);
            if (ordinal < 0)
            {
                _windows.Add((startDate, endDate));
                ordinal = _windows.Count - 1;
            }
        }

        return new Window(start.AddHours(hoursIntoWindow), _recordsPerWindow(ordinal));
    }

    /// <summary>
    /// One suspended basal per record (mapped to both a state span and a temp basal), one reservoir
    /// change (a device event) and one pump alarm (a system event). The other basal series are sent empty, as
    /// Glooko sends a series without points.
    /// </summary>
    private static string GraphPayload(
        Window window, bool withBolusAndGlucose, bool withoutLgsPlgs, string v3BolusAmounts, string? v3PenAmounts, bool withEveryBolusSeries,
        string? tempBasalRate)
    {
        var series = string.Join(",",
            Property("suspendBasal", window, at => $"{{\"x\":{Unix(at)},\"duration\":1800,\"label\":\"Suspended\"}}"),
            Property("reservoirChange", window, at => $"{{\"x\":{Unix(at)},\"label\":\"Reservoir change\"}}"),
            Property("pumpAlarm", window, at => $"{{\"x\":{Unix(at)},\"alarmType\":\"OCCLUSION\",\"label\":\"Occlusion\"}}"),
            "\"scheduledBasal\":[]",
            tempBasalRate is null
                ? "\"temporaryBasal\":[]"
                : Property("temporaryBasal", window, at => $"{{\"x\":{Unix(at)},\"duration\":1800,\"y\":{tempBasalRate}}}"));
        if (!withoutLgsPlgs)
            series += ",\"lgsPlgs\":[]";
        if (withEveryBolusSeries)
            series += ",\"automaticBolus\":[],\"injectionBolus\":[]";

        if (v3PenAmounts is not null)
            series += "," + string.Join(",", new[] { "gkInsulinBasal", "gkInsulinBolus" }.Select(name =>
                Property(name, window, at => $"{{\"x\":{Unix(at)},\"name\":\"Admelog\",{v3PenAmounts}}}")));

        if (withBolusAndGlucose)
            series += "," + string.Join(",",
                Property("deliveredBolus", window,
                    at => $"{{\"x\":{Unix(at)},\"y\":2.5,\"label\":\"Normal\",\"data\":{{{v3BolusAmounts},\"carbsInput\":30.0}}}}"),
                Property("cgmNormal", window,
                    at => $"{{\"x\":{Unix(at)},\"y\":120.0,\"value\":12000}}"));

        return $"{{\"series\":{{{series}}}}}";
    }

    /// <summary>
    /// Every V2 envelope property at once, each holding a number where an array belongs, so whichever
    /// endpoint serves it the response parses and only the records do not.
    /// </summary>
    private const string MalformedPayload =
        """
        {"foods":0,"scheduledBasals":0,"normalBoluses":0,"readings":0,"suspendBasals":0,
         "temporaryBasals":0}
        """;

    /// <summary>
    /// One meal of one food, which the V3 path maps to a single carb intake and a single food entry.
    /// </summary>
    private static string HistoryMealsPayload(string foodCarbs, string mealCarbs) =>
        $$$"""
        {"histories":[{"type":"meals","guid":"meal-1","item":{
          "guid":"meal-1","timestamp":"2026-01-10T08:00:00Z","type":"breakfast","carbs":{{{mealCarbs}}},
          "foods":[{"guid":"food-1","name":"Toast","carbs":{{{foodCarbs}}}}]}}]}
        """;

    private const string GuidlessHistoryMealsPayload =
        """
        {"histories":[{"type":"meals","guid":"meal-1","item":{
          "guid":"meal-1","timestamp":"2026-01-10T08:00:00Z","type":"breakfast","carbs":30.0,
          "foods":[{"name":"Toast ","carbs":30.0}]}}]}
        """;

    /// <summary>
    /// One settings snapshot carrying a basal segment (which maps to a single profile) and an active
    /// basal program (which maps to a single profile state span).
    /// </summary>
    private static string DeviceSettingsPayload() =>
        """
        {"deviceSettings":{"pumps":{"pump-1":{"@TS@":{
          "basalSettings":{"activeBasalProgram":"Default"},
          "pumpProfilesBasal":[{"segments":{"profileName":"Default","current":true,
            "data":[{"segmentStart":0.0,"duration":24.0,"value":0.8}]}}]
        }}}}}
        """.Replace("@TS@", DeviceSettingsTimestamp);

    /// <summary>
    /// A single-property envelope holding one record per <see cref="Window.Records"/>, each an hour
    /// further into the window so no two share a timestamp.
    /// </summary>
    private static string Records(string property, Window window, Func<DateTime, string> record) =>
        $"{{{Property(property, window, record)}}}";

    private static string Property(string property, Window window, Func<DateTime, string> record) =>
        $"\"{property}\":["
        + string.Join(",", Enumerable.Range(1, window.Records).Select(i => record(window.Start.AddHours(i))))
        + "]";

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ssZ");

    private static long Unix(DateTime at) => new DateTimeOffset(at, TimeSpan.Zero).ToUnixTimeSeconds();

    private static string? QueryValue(string query, string key) => query
        .TrimStart('?')
        .Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(pair => pair.Split('=', 2))
        .Where(pair => pair.Length == 2 && pair[0] == key)
        .Select(pair => Uri.UnescapeDataString(pair[1]))
        .FirstOrDefault();

    private static bool Matches(string pathAndQuery, string endpoint) =>
        pathAndQuery.Contains(endpoint, StringComparison.OrdinalIgnoreCase);

    private static Task<HttpResponseMessage> Json(string body) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
}
