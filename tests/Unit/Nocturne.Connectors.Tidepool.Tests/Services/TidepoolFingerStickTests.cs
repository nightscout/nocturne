using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Services;

/// <summary>Finger sticks over whole runs, against an account that answers for the time it is asked for.</summary>
public class TidepoolFingerStickTests
{
    private static readonly DateTime Noon = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly FakeTimeProvider _clock = new(Noon);
    private readonly StoringConnectorPublisher _store = new();
    private readonly Account _account = new();
    private readonly TidepoolConnectorConfiguration _config = new() { Username = "user@example.com", Password = "secret" };

    private static JsonObject Stick(
        string id, DateTime at, double mgdl = 120, string? subType = null, string device = "meter") => new()
        {
            ["id"] = id,
            ["type"] = "smbg",
            ["subType"] = subType,
            ["deviceId"] = device,
            ["time"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["units"] = "mg/dL",
            ["value"] = mgdl,
        };

    private static JsonObject Linked(string id, DateTime at, double mgdl = 120, string device = "pump") =>
        Stick(id, at, mgdl, "linked", device);

    private IEnumerable<BGCheck> Checks => _store.Stored.Values.OfType<BGCheck>();

    private IEnumerable<string> CheckIds => Checks.Select(check => check.LegacyId!["tidepool_".Length..]);

    private IEnumerable<string> ReadingIds =>
        _store.Stored.Values.OfType<SensorGlucose>().Select(reading => reading.LegacyId!["tidepool_".Length..]);

    /// <summary>A finger stick as the connector stored it before.</summary>
    private Task StoredAsReadingAsync(params JsonObject[] sticks) => _store.PublishSensorGlucoseAsync(
        sticks.Select(stick => new SensorGlucose
        {
            LegacyId = $"tidepool_{stick["id"]}",
            Timestamp = DateTime.Parse(stick["time"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
            Mgdl = stick["value"]!.GetValue<double>(),
        }), DataSources.TidepoolConnector, WriteOrigin.Live);

    private async Task<SyncResult> SyncAsync(SyncRequest? request = null)
    {
        _store.Watermark = Checks.Any() ? Checks.Max(check => check.Timestamp) : null;
        var resolver = new ConnectorServerResolver<TidepoolConnectorConfiguration>(null, null, "api.tidepool.example");
        var service = new TidepoolConnectorService(
            new HttpClient(_account), resolver, NullLogger<TidepoolConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            new TidepoolAuthTokenProvider(
                new HttpClient(_account), new ConnectorTokenCache(_clock), resolver, ResolvedTenant.Accessor(),
                NullLogger<TidepoolAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), _clock),
            _clock, _store);
        return request is null
            ? await service.SyncDataAsync(_config, CancellationToken.None)
            : await service.SyncDataAsync(request, _config, CancellationToken.None);
    }

    [Fact]
    public async Task AFingerStick_IsABloodGlucoseCheckAndNoSensorReading()
    {
        _account.Sticks.Add(Stick("s1", Noon.AddHours(-2), 143));

        (await SyncAsync()).Success.Should().BeTrue();

        Checks.Should().ContainSingle().Which.Should().Match<BGCheck>(check =>
            check.LegacyId == "tidepool_s1" && check.Mgdl == 143 && check.Units == GlucoseUnit.MgDl
            && check.GlucoseType == GlucoseType.Finger && check.Timestamp == Noon.AddHours(-2));
        ReadingIds.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, GlucoseType.Finger)]
    [InlineData("manual", GlucoseType.Finger)]
    [InlineData("linked", GlucoseType.Finger)]
    [InlineData("scanned", GlucoseType.Sensor)]
    public async Task AScannedRecord_IsMarkedAsFromASensor(string? subType, GlucoseType type)
    {
        _account.Sticks.Add(Stick("s1", Noon.AddHours(-2), subType: subType));

        await SyncAsync();

        Checks.Should().ContainSingle().Which.GlucoseType.Should().Be(type);
    }

    [Fact]
    public async Task AFingerStickInMmol_IsStoredInMgdl_AndOneWithNoValueOrTimeIsLeftOut()
    {
        var mmol = Stick("s1", Noon.AddHours(-2), 10);
        mmol["units"] = "mmol/L";
        var timeless = Stick("s3", Noon);
        timeless.Remove("time");
        _account.Sticks.AddRange([mmol, Stick("s2", Noon.AddHours(-1), 0), timeless]);

        (await SyncAsync()).Success.Should().BeTrue();

        Checks.Should().ContainSingle().Which.Mgdl.Should().BeApproximately(180.2, 0.1);
    }

    /// <summary>The meter is uploaded days after the pump, so the copy is stored before its original is known.</summary>
    [Fact]
    public async Task ACopyInAPump_GivesWayToTheMeterUploadedLater()
    {
        _account.Sticks.Add(Linked("pump", Noon.AddHours(-2)));
        await SyncAsync();
        CheckIds.Should().Equal("pump");

        _account.Sticks.Add(Stick("meter", Noon.AddHours(-2).AddMinutes(-4)));
        _clock.Advance(TidepoolConstants.LookBackInterval);
        await SyncAsync();
        CheckIds.Should().Equal("meter");

        _clock.Advance(TimeSpan.FromMinutes(5));
        await SyncAsync();
        CheckIds.Should().Equal("meter");
    }

    /// <summary>A read that starts between a copy and its original does not store the copy.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public async Task ACopyAtTheStartOfARead_IsNotStored(int minutesBeforeTheRead)
    {
        await SyncAsync();
        _account.Sticks.AddRange(
        [
            Stick("newest", Noon.AddMinutes(-30), 200),
            Stick("meter", Noon.AddMinutes(-35 - minutesBeforeTheRead)),
            Linked("pump", Noon.AddMinutes(-35)),
        ]);
        await _store.PublishBGChecksAsync(
            [new BGCheck { LegacyId = "tidepool_newest", Timestamp = Noon.AddMinutes(-30) }], "", WriteOrigin.Live);

        await SyncAsync();

        CheckIds.Should().NotContain("pump");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyFingerSticksOn_AreAskedForWithoutSensorGlucose(bool only)
    {
        _config.SyncGlucose = !only;
        _account.Sticks.Add(Stick("s1", Noon.AddHours(-2)));

        await SyncAsync();

        CheckIds.Should().Equal("s1");
        _account.Queries.Any(query => query.Contains("type=cbg", StringComparison.Ordinal)).Should().Be(!only);
    }

    /// <summary>
    /// Every finger stick stored as a sensor reading becomes a check, however old, at the first run. One that was never
    /// stored and is older than a first sync reads stays out, as the rest of the account does.
    /// </summary>
    [Fact]
    public async Task StoredReadingsOfFingerSticks_BecomeChecks_OnceForTheWholeAccount()
    {
        JsonObject[] stored = [Stick("old", Noon.AddYears(-3)), Stick("week", Noon.AddDays(-7)), Stick("new", Noon.AddHours(-3))];
        _account.Sticks.AddRange([.. stored, Stick("never", Noon.AddYears(-2)), Stick("missed", Noon.AddMonths(-2))]);
        await StoredAsReadingAsync([.. stored, Stick("sensor", Noon.AddDays(-7))]);

        (await SyncAsync()).Success.Should().BeTrue();

        CheckIds.Should().BeEquivalentTo("old", "week", "new", "missed");
        ReadingIds.Should().Equal("sensor");
        _account.Queries.Count(query => query.EndsWith("type=smbg", StringComparison.Ordinal)).Should().Be(1);

        _account.Queries.Clear();
        _clock.Advance(TimeSpan.FromDays(40));
        await SyncAsync();
        _account.Queries.Should().NotContain(query => query.EndsWith("type=smbg", StringComparison.Ordinal));
    }

    /// <summary>Only the last day is announced and sent on, so years of finger sticks do not go out one by one.</summary>
    [Fact]
    public async Task OnlyTheLastDayOfAHistory_IsAnnounced()
    {
        JsonObject[] sticks = [Stick("old", Noon.AddHours(-25)), Stick("new", Noon.AddHours(-23))];
        _account.Sticks.AddRange(sticks);
        await StoredAsReadingAsync(sticks);
        _config.SyncManualBG = false;

        await SyncAsync();

        _store.DeletedReadings.Select(delete => (delete.LegacyIds.Single(), delete.Origin)).Should().BeEquivalentTo(
            [("tidepool_new", WriteOrigin.Live), ("tidepool_old", WriteOrigin.Backfill)]);
    }

    /// <summary>With finger sticks off none is added, but one that is stored as a sensor reading still stops counting as one.</summary>
    [Fact]
    public async Task WithFingerSticksOff_OnlyStoredReadingsAreCorrected()
    {
        var stored = Stick("stored", Noon.AddHours(-3));
        _account.Sticks.AddRange([stored, Stick("other", Noon.AddHours(-2))]);
        await StoredAsReadingAsync(stored);
        _config.SyncManualBG = false;

        await SyncAsync();
        CheckIds.Should().Equal("stored");
        ReadingIds.Should().BeEmpty();

        _account.Queries.Clear();
        _clock.Advance(TimeSpan.FromDays(1));
        await SyncAsync();
        _account.Queries.Should().NotContain(query => query.Contains("type=smbg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFingerStickAPersonDeletedAsAReading_StaysDeleted_AndHidesNoCopyTheyLeft()
    {
        _account.Sticks.AddRange(
            [Stick("deleted", Noon.AddHours(-5), 90), Stick("meter", Noon.AddHours(-2)), Linked("pump", Noon.AddHours(-2))]);
        _store.ReadingsDeletedByPerson.UnionWith(["tidepool_deleted", "tidepool_meter"]);

        await SyncAsync();

        CheckIds.Should().Equal("pump");
    }

    /// <summary>A copy that was stored as a reading is deleted without a check of its own.</summary>
    [Fact]
    public async Task AStoredReadingOfACopy_IsDeleted()
    {
        JsonObject[] sticks = [Stick("meter", Noon.AddDays(-60)), Linked("pump", Noon.AddDays(-60).AddMinutes(3))];
        _account.Sticks.AddRange(sticks);
        await StoredAsReadingAsync(sticks);

        await SyncAsync();

        CheckIds.Should().Equal("meter");
        ReadingIds.Should().BeEmpty();
    }

    /// <summary>A read of the whole account that fails is made again after its retry interval. Meanwhile new sticks arrive.</summary>
    [Fact]
    public async Task AHistoryThatFails_IsReadAgain_AndHoldsBackNoNewStick()
    {
        var old = Stick("old", Noon.AddYears(-1));
        _account.Sticks.AddRange([old, Stick("new", Noon.AddMinutes(-10))]);
        await StoredAsReadingAsync(old);
        _account.Refuses = query => query.EndsWith("type=smbg", StringComparison.Ordinal);

        (await SyncAsync()).Success.Should().BeFalse();
        CheckIds.Should().Equal("new");
        ReadingIds.Should().Equal("old");

        _account.Refuses = _ => false;
        _account.Sticks.Add(Stick("newer", Noon));
        _clock.Advance(TidepoolConstants.LookBackRetryInterval - TimeSpan.FromMinutes(1));
        await SyncAsync();
        CheckIds.Should().BeEquivalentTo("new", "newer");
        ReadingIds.Should().Equal("old");

        _clock.Advance(TimeSpan.FromMinutes(1));
        await SyncAsync();
        CheckIds.Should().BeEquivalentTo("new", "newer", "old");
        ReadingIds.Should().BeEmpty();
    }

    /// <summary>A copy gives way only to an original that is stored in its place.</summary>
    [Fact]
    public async Task ACopyWhoseOriginalIsNotStored_Stays()
    {
        var copy = Linked("pump", Noon.AddHours(-2));
        _account.Sticks.AddRange([Stick("meter", Noon.AddHours(-2)), copy]);
        await StoredAsReadingAsync(copy);
        _config.SyncManualBG = false;

        await SyncAsync();

        CheckIds.Should().Equal("pump");
    }

    /// <summary>An original just before the start of a read is stored by the read that hides its copy.</summary>
    [Fact]
    public async Task TheOriginalOfAHiddenCopy_IsStoredWithIt()
    {
        await SyncAsync();
        _account.Sticks.AddRange([Stick("meter", Noon.AddMinutes(-35)), Linked("pump", Noon.AddMinutes(-28)), Stick("newest", Noon.AddMinutes(-25), 200)]);
        await _store.PublishBGChecksAsync(
            [new BGCheck { LegacyId = "tidepool_newest", Timestamp = Noon.AddMinutes(-25) }], "", WriteOrigin.Live);

        await SyncAsync();

        CheckIds.Should().BeEquivalentTo("newest", "meter");
    }

    /// <summary>Finger sticks switched on later are read from the start of a first sync, although their history was read while they were off.</summary>
    [Fact]
    public async Task FingerSticksSwitchedOnLater_AreReadFromTheStart()
    {
        _account.Sticks.Add(Stick("s1", Noon.AddMonths(-3)));
        _config.SyncManualBG = false;
        await SyncAsync();
        CheckIds.Should().BeEmpty();

        _config.SyncManualBG = true;
        await SyncAsync();
        CheckIds.Should().Equal("s1");
    }

    /// <summary>A run that stops while it deletes leaves nothing that the next run takes for a test of its own.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ALongHistoryThatStops_EndsWithEveryTestOnce(int deletesDone)
    {
        var tests = TidepoolConnectorService.FingerStickBatch + 1;
        var sticks = Enumerable.Range(1, tests).SelectMany(i => new[]
        {
            Stick($"meter{i}", Noon.AddYears(-1).AddHours(-i).AddMinutes(3)), Linked($"pump{i}", Noon.AddYears(-1).AddHours(-i)),
        }).ToArray();
        _account.Sticks.AddRange(sticks);
        await StoredAsReadingAsync(sticks);
        _store.FailsReadingDelete = () => _store.DeletedReadings.Count >= deletesDone;

        (await SyncAsync()).Success.Should().BeFalse();
        _store.FailsReadingDelete = () => false;
        _clock.Advance(TidepoolConstants.LookBackRetryInterval);
        (await SyncAsync()).Success.Should().BeTrue();

        CheckIds.Should().BeEquivalentTo(Enumerable.Range(1, tests).Select(i => $"meter{i}"));
        ReadingIds.Should().BeEmpty();
    }

    /// <summary>An account with no other treatment writes its first ones as a backfill. A check in the place of a reading is announced with its delete.</summary>
    [Fact]
    public async Task ACheckInThePlaceOfARecentReading_IsAnnounced()
    {
        JsonObject[] sticks = [Stick("old", Noon.AddHours(-25)), Stick("new", Noon.AddHours(-23))];
        _account.Sticks.AddRange(sticks);
        await StoredAsReadingAsync(sticks);

        await SyncAsync();

        _store.CheckOrigins.Should().Contain("tidepool_new", WriteOrigin.Live).And.Contain("tidepool_old", WriteOrigin.Backfill);
    }

    /// <summary>An account that is empty when it is connected, and gets months of data by hand days later.</summary>
    [Fact]
    public async Task AFirstUploadAfterConnecting_IsReadWhole()
    {
        await SyncAsync();
        _clock.Advance(TimeSpan.FromDays(3));
        var sensor = Stick("sensor", Noon.AddMonths(-5));
        sensor["type"] = "cbg";
        _account.Sticks.AddRange([sensor, Stick("stick", Noon.AddMonths(-5))]);

        await SyncAsync();

        ReadingIds.Should().Equal("sensor");
        CheckIds.Should().Equal("stick");
    }

    [Fact]
    public async Task ALongHistory_IsWrittenInBatches()
    {
        var sticks = Enumerable.Range(1, TidepoolConnectorService.FingerStickBatch + 1)
            .Select(i => Stick($"s{i}", Noon.AddDays(-2).AddHours(-i), 50 + i)).ToArray();
        _account.Sticks.AddRange(sticks);
        await StoredAsReadingAsync(sticks);

        await SyncAsync();

        CheckIds.Should().HaveCount(sticks.Length);
        ReadingIds.Should().BeEmpty();
        _store.DeletedReadings.Select(delete => delete.LegacyIds.Count).Should().Equal(TidepoolConnectorService.FingerStickBatch, 1);
    }

    [Fact]
    public async Task ARangeAPersonAsksFor_CorrectsTheReadingsInIt()
    {
        JsonObject[] sticks = [Stick("in", Noon.AddDays(-10)), Stick("out", Noon.AddDays(-20))];
        _account.Sticks.AddRange(sticks);
        await StoredAsReadingAsync(sticks);
        await _store.PublishBGChecksAsync([new BGCheck { LegacyId = "tidepool_x", Timestamp = Noon }], "", WriteOrigin.Live);

        await SyncAsync(new SyncRequest { From = Noon.AddDays(-11), To = Noon.AddDays(-9), DataTypes = [SyncDataType.ManualBG] });

        CheckIds.Should().BeEquivalentTo("in", "x");
        ReadingIds.Should().Equal("out");
    }

    /// <summary>Tidepool's sign-in and its data endpoint, which gives the records of the types and times it is asked for.</summary>
    private sealed class Account : HttpMessageHandler
    {
        public List<JsonObject> Sticks { get; } = [];

        public List<string> Queries { get; } = [];

        public Func<string, bool> Refuses { get; set; } = _ => false;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/auth/login")
            {
                var signedIn = Json("""{"userid":"user-1"}""");
                signedIn.Headers.Add(TidepoolConstants.Headers.SessionToken, "session-token");
                return Task.FromResult(signedIn);
            }

            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            Queries.Add(query);
            if (Refuses(query))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var asked = HttpUtility.ParseQueryString(request.RequestUri.Query);
            var records = Sticks.Where(stick => asked["type"]!.Split(',').Contains(stick["type"]!.GetValue<string>())
                && (stick["time"]?.GetValue<string>() is not { } time
                    || (!(TimeOf(time) < Bound("startDate")) && !(TimeOf(time) > Bound("endDate")))));
            return Task.FromResult(Json(new JsonArray([.. records.Select(record => record.DeepClone())]).ToJsonString()));

            DateTime? Bound(string name) => asked[name] is { } bound ? TimeOf(bound) : null;
        }

        private static DateTime TimeOf(string text) =>
            DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
