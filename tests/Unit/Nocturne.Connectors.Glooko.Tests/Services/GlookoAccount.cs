using System.Collections;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// One Glooko account answered from literal JSON, and every record a sync of it publishes. Like Glooko, it serves
/// only the graph series and the window a request asks for, and nothing to a cursor that is past its last record.
/// </summary>
internal sealed class GlookoAccount
{
    public const string Users = "/api/v3/session/users";
    public const string Graph = "/api/v3/graph/data";
    public const string Histories = "/api/v3/users/summary/histories";

    /// <summary>The guid a page ends at. A cursor that holds it has no more records to read.</summary>
    public const string LastGuid = "last";

    private const string NoRecords = """{"lastPage":true}""";

    public static readonly DateTime Now = new(2026, 7, 21, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime UploadedAt = Now.AddHours(-2);

    private readonly FakeHttpHandler _glooko;
    private readonly GlookoConnectorService _service;

    /// <summary>Accounts on both sides of UTC, one in daylight saving time and one on a half hour.</summary>
    public static TheoryData<string, int> Zones => new()
    {
        { "Australia/Brisbane", 600 },
        { "Asia/Kolkata", 330 },
        { "America/New_York", -240 },
    };

    public GlookoAccount()
    {
        var timeline = new Mock<ITimezoneTimelineService>();
        timeline.Setup(t => t.GetTimelineAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => [.. History]);
        timeline.Setup(t => t.EnsureOriginAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string zone, CancellationToken _) =>
            {
                if (History.Count > 0)
                    return false;
                History.Add(From(zone, DateTime.MinValue));
                return true;
            });

        DeviceClock.Setup(c => c.GetObservationsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ClockEvidenceStored ? [new DeviceClockObservation()] : []);
        DeviceClock.Setup(c => c.RecordObservationsAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<DeviceClockObservation>>(), It.IsAny<double?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IReadOnlyList<DeviceClockObservation> seen, double? offset, bool _, CancellationToken _) =>
            {
                Observations.AddRange(seen);
                ExpectedOffset = offset;
                return Measured;
            });

        var settings = new Mock<ITherapySettingsResolver>();
        settings.Setup(s => s.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ProfileZone);

        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.State).Returns(State);
        publisher.SetupGet(p => p.Glucose).Returns(Capture.Of<IGlucosePublisher>(this));
        publisher.SetupGet(p => p.Treatments).Returns(Capture.Of<ITreatmentPublisher>(this));
        publisher.SetupGet(p => p.Device).Returns(Capture.Of<IDevicePublisher>(this));
        publisher.SetupGet(p => p.Metadata).Returns(Capture.Of<IMetadataPublisher>(this));
        publisher.SetupGet(p => p.Copied).Returns(Capture.Of<ICopiedRecords>(this));

        _glooko = new FakeHttpHandler(Answer);
        _service = new GlookoConnectorService(
            new HttpClient(_glooko),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            new LoggerFactory([Log]).CreateLogger<GlookoConnectorService>(),
            Mock.Of<IRetryDelayStrategy>(),
            new StaticGlookoTokenProvider(Clock),
            Clock,
            publisher.Object,
            mealMatchLinker: Linker.Object,
            timezoneTimelineService: timeline.Object,
            deviceClockService: DeviceClock.Object,
            endpointPause: TimeSpan.Zero,
            therapySettings: settings.Object);
    }

    public ListLoggerProvider Log { get; } = new();

    /// <summary>What Glooko answers, by path. A path that is missing holds no records.</summary>
    public Dictionary<string, string> Answers { get; init; } = [];

    /// <summary>The paths that answer with an error.</summary>
    public Dictionary<string, HttpStatusCode> Fails { get; } = [];

    /// <summary>The histories answer as it is, with no window applied, or null.</summary>
    public string? RawHistories { get; set; }

    /// <summary>The graph answer as it is, with no series left out and no window applied, or null.</summary>
    public string? RawGraph { get; set; }

    /// <summary>What happens at Glooko after it answered a request with 403, as a new sign-in finds it.</summary>
    public Action? AfterForbidden { get; set; }

    /// <summary>The path whose next request finds the session ended, or null.</summary>
    public string? SessionEndsAt { get; set; }

    /// <summary>Runs when <see cref="SessionEndsAt"/> ends the session, before the sync signs in again.</summary>
    public Action? OnSessionEnd { get; set; }

    /// <summary>What a path answers a request that reads on from a guid.</summary>
    public Dictionary<(string Path, string Guid), string> NextPages { get; } = [];

    public List<TimezoneTimelineEntry> History { get; init; } = [];
    public string? ProfileZone { get; set; }
    public IReadOnlyList<DeviceClockSegment> Measured { get; init; } = [];
    public bool ClockEvidenceStored { get; init; } = true;
    public Mock<IDeviceClockService> DeviceClock { get; } = new();
    public List<DeviceClockObservation> Observations { get; } = [];
    public double? ExpectedOffset { get; private set; }
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(Now));
    public InMemoryConnectorStateStore State { get; } = new();

    /// <summary>The time of the newest record the store says it holds, or null when it holds none.</summary>
    public DateTime? LatestStored { get; init; }

    /// <summary>Whether the store refuses a batch of records.</summary>
    public Func<IReadOnlyList<object>, bool> Refuses { get; set; } = _ => false;

    /// <summary>The state the food catalog gives each entry it takes, or null when it names none of them.</summary>
    public ConnectorFoodEntryStatus? FoodStatus { get; set; }

    /// <summary>Whether the store cannot say which carb intakes it holds.</summary>
    public bool CarbLookupFails { get; set; }

    /// <summary>Whether the store cannot list the carbs it holds between two times.</summary>
    public bool CarbRangeFails { get; set; }

    /// <summary>The basal schedules the store holds from earlier syncs.</summary>
    public List<BasalSchedule> StoredBasals { get; } = [];

    /// <summary>Whether the store cannot say which basal schedules it holds.</summary>
    public bool BasalLookupFails { get; set; }

    public Mock<IMealMatchLinker> Linker { get; } = new();

    /// <summary>The returns of foods to carbs read again, each with whether no more such carbs can come.</summary>
    public List<bool> FoodReturns { get; } = [];

    public bool FoodReturnFails { get; init; }

    public List<(object Record, WriteOrigin? Origin)> Published { get; } = [];
    public List<object> Moved { get; } = [];

    /// <summary>The basals whose rate and length a sync gave to their stored rows, where they differ.</summary>
    public List<TempBasal> Corrected { get; } = [];

    public bool RefusesCorrections { get; set; }

    /// <summary>The ids of the rows a sync removed by id.</summary>
    public List<string> Removed { get; } = [];

    /// <summary>The state spans among <see cref="Removed"/>, each with the category it was withdrawn as.</summary>
    public List<(StateSpanCategory Category, string Id)> RemovedSpans { get; } = [];

    public GlookoConnectorConfiguration Config { get; } = new()
    {
        ConnectSource = ConnectSource.Glooko,
        Email = "user@example.com",
        Password = "secret",
        Server = "eu",
        V3IncludeCgmBackfill = true,
    };

    public IReadOnlyList<T> Of<T>() => [.. Published.Select(p => p.Record).OfType<T>()];

    public static TimezoneTimelineEntry From(string zone, DateTime at) => new() { Timezone = zone, EffectiveFrom = at };

    /// <summary>The Unix seconds Glooko sends for a wall-clock time of 20 July 2026: the wall clock stamped as UTC.</summary>
    public static long X(string wall) => new DateTimeOffset(Wall(wall)).ToUnixTimeSeconds();

    /// <summary>The instant a wall-clock time of 20 July 2026 names, in an account that many minutes east of UTC.</summary>
    public static DateTime Utc(string wall, int offsetMinutes) => Wall(wall).AddMinutes(-offsetMinutes);

    private static DateTime Wall(string wall) => Instant("2026-07-20T" + wall + ":00Z");

    private static DateTime Instant(string at) =>
        DateTime.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    /// <summary>An open-ended request for every type, or for <paramref name="types"/>, from two days ago.</summary>
    public Task<SyncResult> SyncAsync(params SyncDataType[] types) =>
        SyncAsync(new SyncRequest { From = Now.AddDays(-2), DataTypes = [.. types] });

    public Task<SyncResult> SyncAsync(SyncRequest request) =>
        _service.SyncDataAsync(request, Config, CancellationToken.None);

    public IReadOnlyList<Uri> Requests => [.. _glooko.Requests.Select(request => request.Uri!)];

    /// <summary>One query value of each request to <paramref name="path"/>; null for a request without it.</summary>
    /// <param name="after">How many of the account's first requests to leave out.</param>
    public IReadOnlyList<string?> Asked(string path, string key, int after = 0) =>
        [.. Requests.Skip(after).Where(uri => uri.AbsolutePath == path).Select(uri => Query(uri)[key].FirstOrDefault())];

    private static ILookup<string, string> Query(Uri uri) =>
        uri.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
            .ToLookup(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[^1]));

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (uri.AbsolutePath == SessionEndsAt)
        {
            SessionEndsAt = null;
            OnSessionEnd?.Invoke();
            return FakeHttpHandler.Status(HttpStatusCode.Unauthorized);
        }

        if (Fails.TryGetValue(uri.AbsolutePath, out var status))
        {
            if (status == HttpStatusCode.Forbidden)
                AfterForbidden?.Invoke();
            return FakeHttpHandler.Status(status);
        }

        if (uri.AbsolutePath == Histories && (RawHistories ?? (Answers.ContainsKey(Histories) ? null : """{"histories":[]}""")) is { } raw)
            return FakeHttpHandler.Json(raw);

        if (uri.AbsolutePath == Graph && RawGraph is not null)
            return FakeHttpHandler.Json(RawGraph);

        var query = Query(uri);
        if (!Answers.TryGetValue(uri.AbsolutePath, out var json)
            || (query["lastUpdatedAt"].FirstOrDefault() is { } cursor && Instant(cursor) > UploadedAt)
            || query["lastGuid"].Contains(LastGuid))
            return FakeHttpHandler.Json(NoRecords);

        if (NextPages.TryGetValue((uri.AbsolutePath, query["lastGuid"].FirstOrDefault() ?? ""), out var next))
            return FakeHttpHandler.Json(next);

        return FakeHttpHandler.Json(uri.AbsolutePath switch
        {
            Graph => InWindow(json, "series", query, (points, name) => query["series[]"].Contains(name), point => point["x"]!.GetValue<long>()),
            Histories => InWindow(json, null, query, (_, _) => true,
                entry => new DateTimeOffset(Instant(entry["item"]!["timestamp"]!.GetValue<string>())).ToUnixTimeSeconds()),
            _ => json,
        });
    }

    private static string InWindow(
        string json, string? envelope, ILookup<string, string> query, Func<JsonArray, string, bool> asked, Func<JsonNode, long> at)
    {
        var from = new DateTimeOffset(Instant(query["startDate"].First())).ToUnixTimeSeconds();
        var to = new DateTimeOffset(Instant(query["endDate"].First())).ToUnixTimeSeconds();
        var root = JsonNode.Parse(json)!.AsObject();
        var lists = envelope is null ? root : root[envelope]!.AsObject();
        foreach (var (name, records) in lists.ToList())
        {
            if (!asked(records!.AsArray(), name))
                lists.Remove(name);
            else
                lists[name] = new JsonArray([.. records.AsArray().Where(r => r is null || (at(r) >= from && at(r) <= to)).Select(r => r?.DeepClone())]);
        }

        return root.ToJsonString();
    }

    /// <summary>
    /// Keeps every record of every type it is given, with its origin, or refuses the batches the test names.
    /// <see cref="InterceptingPublisher"/> notes only that a type was published, and
    /// <see cref="StoringConnectorPublisher"/> refuses no publish, drops the origin and does not hold profiles or activities.
    /// </summary>
    public class Capture : DispatchProxy
    {
        private GlookoAccount _account = null!;

        public static T Of<T>(GlookoAccount account) where T : class
        {
            var proxy = Create<T, Capture>();
            ((Capture)(object)proxy)._account = account;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var returned = method!.ReturnType;
            var records = args?.FirstOrDefault() is IEnumerable given and not string ? given.Cast<object>().ToList() : null;
            if (returned == typeof(Task<bool>) && records is not null)
            {
                if (_account.Refuses(records))
                    return Task.FromResult(false);
                if (method.Name.StartsWith("Redate", StringComparison.Ordinal))
                    _account.Moved.AddRange(records);
                else
                    Keep(records);
                return Task.FromResult(true);
            }

            if (returned == typeof(Task<IReadOnlyList<ConnectorFoodEntry>>))
            {
                if (_account.Refuses(records!))
                    return Task.FromResult<IReadOnlyList<ConnectorFoodEntry>?>(null);
                Keep(records!);
                return Task.FromResult<IReadOnlyList<ConnectorFoodEntry>?>(_account.FoodStatus is { } status
                    ? [.. records!.Cast<ConnectorFoodEntryImport>().Select(food => new ConnectorFoodEntry
                        { Id = Guid.CreateVersion7(), ExternalEntryId = food.ExternalEntryId, Carbs = food.Carbs, Status = status })]
                    : []);
            }

            if (_account.CarbRangeFails && returned == typeof(Task<IReadOnlyList<CarbIntake>>))
                return Task.FromException<IReadOnlyList<CarbIntake>>(new ConnectorStoreUnavailableException("down", new TimeoutException()));

            if (method.Name == nameof(ITreatmentPublisher.ReturnFoodsAsync))
            {
                _account.FoodReturns.Add(args!.OfType<bool>().Single());
                if (_account.FoodReturnFails)
                    return Task.FromException<int>(new ConnectorStoreUnavailableException("down", new TimeoutException()));
            }

            if (method.Name == nameof(ITreatmentPublisher.CorrectTempBasalsAsync))
            {
                if (_account.RefusesCorrections)
                    return Task.FromException<int>(new ConnectorStoreUnavailableException("down", new TimeoutException()));
                _account.Corrected.AddRange(records!.Cast<TempBasal>());
            }

            if (method.Name == nameof(IMetadataPublisher.GetMealNamesAsStoredAsync))
                return Task.FromResult<IReadOnlyDictionary<string, string>>(records!.Cast<string>().ToDictionary(name => name));

            if (method.Name == nameof(IMetadataPublisher.GetStoredBasalSchedulesAsync))
                return _account.BasalLookupFails
                    ? Task.FromException<IReadOnlyList<BasalSchedule>>(new ConnectorStoreUnavailableException("down", new TimeoutException()))
                    : Task.FromResult<IReadOnlyList<BasalSchedule>>([
                        .. _account.StoredBasals.Where(basal => basal.DataSource == (string)args![0]!
                            && ((IReadOnlyCollection<string>)args[1]!).Contains(basal.ProfileName))]);

            if (method.Name == nameof(IMetadataPublisher.GetTakenFoodEntryIdsAsync))
            {
                var asked = args!.OfType<IReadOnlyCollection<string>>().Single();
                return Task.FromResult<IReadOnlyDictionary<string, string?>>(_account.Of<ConnectorFoodEntryImport>()
                    .Where(food => asked.Contains(food.ExternalEntryId)).DistinctBy(food => food.ExternalEntryId)
                    .ToDictionary(food => food.ExternalEntryId, food => food.MealName));
            }

            if (method.Name == nameof(ITreatmentPublisher.GetHeldCarbIntakeIdsAsync))
                return Task.FromResult(new HeldLegacyIds(
                    _account.Of<CarbIntake>().Select(carb => carb.LegacyId!).Where(records!.Contains).ToHashSet(), new HashSet<string>()));

            if (returned == typeof(Task<IReadOnlyDictionary<string, string?>>))
                return Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>());

            if (returned == typeof(Task<IReadOnlyDictionary<string, CarbIntake>>))
                return _account.CarbLookupFails
                    ? Task.FromException<IReadOnlyDictionary<string, CarbIntake>>(new TimeoutException())
                    : Task.FromResult<IReadOnlyDictionary<string, CarbIntake>>(_account.Of<CarbIntake>()
                        .Where(carb => records!.Contains(carb.LegacyId!)).DistinctBy(carb => carb.LegacyId)
                        .ToDictionary(carb => carb.LegacyId!));

            if (returned == typeof(Task<int>) && args?.OfType<IReadOnlySet<string>>().FirstOrDefault() is { } ids)
            {
                _account.Removed.AddRange(ids);
                _account.RemovedSpans.AddRange(args.OfType<StateSpanCategory>().SelectMany(category => ids.Select(id => (category, id))));
            }

            if (returned == typeof(Task<DateTime?>))
                return Task.FromResult(_account.LatestStored);

            var result = returned.GetGenericArguments()[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result)
                .Invoke(null, [result.IsValueType ? Activator.CreateInstance(result) : null]);

            void Keep(List<object> kept) => _account.Published.AddRange(
                kept.Select(record => (record, args!.OfType<WriteOrigin>().Select(origin => (WriteOrigin?)origin).FirstOrDefault())));
        }
    }
}
