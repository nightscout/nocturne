using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests.Services;

/// <summary>What the remote deletes goes from the mirror, and nothing else does.</summary>
[Trait("Category", "Unit")]
public class NocturneRemoteFollowsDeletesTests
{
    private const int PageSize = 50;
    private static readonly DateTime Now = new(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Boluses = NocturneRemoteConstants.Boluses;

    public static TheoryData<SyncDataType, string> Followed => new()
    {
        { SyncDataType.Glucose, NocturneRemoteConstants.SensorGlucose },
        { SyncDataType.ManualBG, NocturneRemoteConstants.BGChecks },
        { SyncDataType.Boluses, NocturneRemoteConstants.Boluses },
        { SyncDataType.BasalInjections, NocturneRemoteConstants.BasalInjections },
        { SyncDataType.CarbIntake, NocturneRemoteConstants.CarbIntake },
        { SyncDataType.BolusCalculations, NocturneRemoteConstants.BolusCalculations },
        { SyncDataType.Notes, NocturneRemoteConstants.Notes },
        { SyncDataType.DeviceEvents, NocturneRemoteConstants.DeviceEvents },
    };

    [Theory]
    [MemberData(nameof(Followed))]
    public async Task ARecordDeletedOnTheRemote_GoesFromTheMirror(SyncDataType type, string endpoint)
    {
        var mirror = new Mirror(endpoint);
        mirror.Both(Now.AddHours(-9));
        var deleted = mirror.OnlyHere(Now.AddHours(-5));
        mirror.Both(Now.AddHours(-1));

        (await mirror.SyncAsync(type)).Success.Should().BeTrue();

        mirror.Deleted.Should().Equal(deleted);
    }

    [Fact]
    public async Task TheNewestRecord_AndTwoAtOneTime_AreFollowedToo()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-9));
        var twin = mirror.OnlyHere(Now.AddHours(-9));
        var newest = mirror.OnlyHere(Now.AddMinutes(-1));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEquivalentTo([twin, newest]);
    }

    /// <summary>An edit there can store a new record at the old time, which lies below where the crawl resumes.</summary>
    [Fact]
    public async Task ARecordThatReplacesADeletedOne_IsStored_AfterTheDelete()
    {
        var mirror = new Mirror(NocturneRemoteConstants.CarbIntake);
        mirror.Both(Now.AddHours(-20));
        var old = mirror.OnlyHere(Now.AddHours(-10));
        var replacement = mirror.OnlyThere(Now.AddHours(-10));
        mirror.Both(Now.AddMinutes(-5));

        await mirror.SyncAsync(SyncDataType.CarbIntake);

        mirror.Log.Should().ContainInOrder($"delete {old}", $"publish {replacement}");
    }

    [Fact]
    public async Task ARecordAPersonDeletedHere_IsNotStoredAgain()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        mirror.DeletedByPerson(Now.AddHours(-10));
        mirror.Both(Now.AddMinutes(-5));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Where(entry => entry.StartsWith("publish", StringComparison.Ordinal))
            .Should().OnlyContain(entry => mirror.IsShared(entry));
    }

    [Fact]
    public async Task ARecordAPersonEditedHere_Stays_AndIsNotAskedFor()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-9));
        var edited = mirror.OnlyHere(Now.AddHours(-5), edited: true);

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEmpty();
        mirror.Remote.Lookups.Should().NotContain(edited);
    }

    /// <summary>A copy the remote hides, or a record it moved, is missing from its list and still there.</summary>
    [Fact]
    public async Task ARecordTheRemoteHasButDoesNotList_Stays_AndIsAskedForAgainOnlyHoursLater()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-9));
        var hidden = mirror.OnlyHere(Now.AddHours(-5));
        mirror.Remote.Hidden.Add(hidden);

        await mirror.SyncAsync(SyncDataType.Boluses);
        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Remote.Lookups.Count(id => id == hidden).Should().Be(1);

        mirror.Time.Advance(TimeSpan.FromHours(7));
        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Remote.Lookups.Count(id => id == hidden).Should().Be(2);
        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>A limited credential is answered 404 for every record older than its window, also for those that exist.</summary>
    [Fact]
    public async Task ACredentialLimitedTo24Hours_DeletesOnlyWhatItWouldSee()
    {
        var mirror = new Mirror(Boluses) { Remote = { VisibleFrom = Now.AddHours(-24) } };
        mirror.Both(Now.AddDays(-30));
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-20));
        var deleted = mirror.OnlyHere(Now.AddHours(-5));

        for (var i = 0; i < 5; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().Equal(deleted);
    }

    /// <summary>The address may name another instance now, with records of its own at the same times.</summary>
    [Fact]
    public async Task AnotherInstanceAtTheAddress_DeletesNothing()
    {
        var mirror = new Mirror(Boluses);
        foreach (var hours in new[] { 200, 30, 20, 10 })
        {
            mirror.OnlyHere(Now.AddHours(-hours));
            mirror.OnlyThere(Now.AddHours(-hours).AddMinutes(1));
        }

        for (var i = 0; i < 3; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>What was followed before the address changed is older than all that both hold since.</summary>
    [Fact]
    public async Task TheHistoryFromAnInstanceFollowedBefore_Stays()
    {
        var mirror = new Mirror(Boluses);
        mirror.OnlyHere(Now.AddDays(-40));
        mirror.OnlyHere(Now.AddHours(-12));
        mirror.OnlyThere(Now.AddDays(-39));
        mirror.Both(Now.AddHours(-6));
        var deleted = mirror.OnlyHere(Now.AddHours(-3));

        for (var i = 0; i < 3; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().Equal(deleted);
    }

    /// <summary>With all of a day deleted, only an older record shows that the remote would serve that day.</summary>
    [Fact]
    public async Task WhenEveryRecordOfTheDayIsGone_AnOlderSharedOneSettlesThem()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-3));
        string[] gone = [mirror.OnlyHere(Now.AddHours(-8)), mirror.OnlyHere(Now.AddHours(-2))];

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEquivalentTo(gone);
    }

    [Fact]
    public async Task ARemoteWhoseReadByIdFindsNothing_DeletesNothing()
    {
        var mirror = new Mirror(Boluses) { Remote = { LookupStatus = HttpStatusCode.NotFound } };
        mirror.Both(Now.AddHours(-9));
        mirror.OnlyHere(Now.AddHours(-5));

        (await mirror.SyncAsync(SyncDataType.Boluses)).Success.Should().BeTrue();

        mirror.Deleted.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task ALookupThatFails_DeletesNothing_AndLeavesTheSyncAlone(HttpStatusCode status)
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-9));
        var unanswered = mirror.OnlyHere(Now.AddHours(-5));
        var gone = mirror.OnlyHere(Now.AddHours(-4));
        mirror.Remote.Failing[unanswered] = status;

        (await mirror.SyncAsync(SyncDataType.Boluses)).Success.Should().BeTrue();

        mirror.Deleted.Should().Equal(gone);
    }

    /// <summary>A sync looks up only so many, and the next ones go on.</summary>
    [Fact]
    public async Task ManyDeletes_AreFollowedOverSeveralSyncs()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-23));
        for (var i = 0; i < 120; i++)
            mirror.OnlyHere(Now.AddMinutes(-10 * i - 1));

        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Deleted.Should().HaveCount(NocturneRemoteConnectorService.LookupsPerType);

        await mirror.SyncAsync(SyncDataType.Boluses);
        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Deleted.Should().HaveCount(120).And.OnlyHaveUniqueItems();
    }

    /// <summary>A walk checks one stretch a sync, and the next walk starts a day after it ended.</summary>
    [Fact]
    public async Task ADeleteOfAnOldRecord_IsFollowedByTheWalkOfTheWholeHistory()
    {
        var mirror = new Mirror(Boluses);
        for (var day = 1; day <= 400; day++)
            mirror.Both(Now.AddDays(-day));
        var old = mirror.OnlyHere(Now.AddDays(-350).AddHours(1));

        var syncs = 0;
        while (mirror.Deleted.Count == 0 && syncs++ < 20)
            await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Deleted.Should().Equal(old);

        for (var i = 0; i < 10; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);
        var second = mirror.OnlyHere(Now.AddDays(-300).AddHours(1));
        for (var i = 0; i < 12; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Deleted.Should().NotContain(second, "the walk that ended is not a day old");

        mirror.Time.Advance(TimeSpan.FromDays(1));
        for (var i = 0; i < 12; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Deleted.Should().Contain(second);
    }

    /// <summary>A range a person asked for, and a type nothing is stored of, are only read.</summary>
    [Fact]
    public async Task ARangedSync_AndAFirstOne_FollowNoDeletes()
    {
        var ranged = new Mirror(Boluses);
        ranged.Both(Now.AddHours(-9));
        ranged.OnlyHere(Now.AddHours(-5));
        await ranged.SyncAsync(SyncDataType.Boluses, new SyncRequest { DataTypes = [SyncDataType.Boluses], From = Now.AddDays(-1), To = Now });
        ranged.Deleted.Should().BeEmpty();

        var first = new Mirror(Boluses);
        first.OnlyThere(Now.AddHours(-9));
        await first.SyncAsync(SyncDataType.Boluses);
        first.Remote.Lookups.Should().BeEmpty();
    }

    private sealed class Mirror : ICopiedRecords
    {
        private readonly Dictionary<string, CopiedRecord> _stored = [];
        private readonly HashSet<string> _deletedByPerson = [];
        private readonly InMemoryConnectorStateStore _state = new();
        private readonly RecordLookups _lookups = new();
        private readonly string _endpoint;

        public Mirror(string endpoint)
        {
            _endpoint = endpoint;
            Remote = new FakeRemote(endpoint);
        }

        public FakeRemote Remote { get; }

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(Now));

        public List<string> Log { get; } = [];

        public List<string> Deleted => [.. Log.Where(e => e.StartsWith("delete ", StringComparison.Ordinal)).Select(e => e[7..])];

        public bool IsShared(string entry) => _stored.ContainsKey(entry[(entry.IndexOf(' ') + 1)..]);

        public string Both(DateTime at) => OnlyHere(at, id: OnlyThere(at));

        public string OnlyHere(DateTime at, bool edited = false, string? id = null)
        {
            id ??= Guid.CreateVersion7().ToString();
            _stored[id] = new CopiedRecord(id, at, edited);
            return id;
        }

        public string OnlyThere(DateTime at)
        {
            var id = Guid.CreateVersion7().ToString();
            Remote.Records[id] = at;
            return id;
        }

        public void DeletedByPerson(DateTime at) => _deletedByPerson.Add(OnlyThere(at));

        public Task<IReadOnlyList<CopiedRecord>> GetNewestAsync<T>(
            string source, DateTime? notAfter, int limit, CancellationToken cancellationToken = default)
            where T : class, IV4Record =>
            Task.FromResult<IReadOnlyList<CopiedRecord>>(
                [.. _stored.Values.Where(r => notAfter is null || r.At <= notAfter).OrderByDescending(r => r.At).Take(limit)]);

        public Task<HeldLegacyIds> GetHeldAsync<T>(
            IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
            where T : class, IV4Record =>
            Task.FromResult(new HeldLegacyIds(
                legacyIds.Where(id => _stored.ContainsKey(id) || _deletedByPerson.Contains(id)).ToHashSet(), _deletedByPerson));

        public Task<int> DeleteAsync<T>(
            string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
            where T : class, IV4Record
        {
            foreach (var id in legacyIds)
            {
                _stored.Remove(id).Should().BeTrue();
                Log.Add($"delete {id}");
            }

            return Task.FromResult(legacyIds.Count);
        }

        private Task<bool> StoreAsync(IEnumerable<IV4Record> records)
        {
            foreach (var record in records)
            {
                Log.Add($"publish {record.LegacyId}");
                if (!_deletedByPerson.Contains(record.LegacyId!))
                    _stored.TryAdd(record.LegacyId!, new CopiedRecord(record.LegacyId!, record.Timestamp, false));
            }

            return Task.FromResult(true);
        }

        public Task<SyncResult> SyncAsync(SyncDataType type, SyncRequest? request = null)
        {
            DateTime? newest = _stored.Count == 0 ? null : _stored.Values.Max(r => r.At);
            var glucose = new Mock<IGlucosePublisher>();
            glucose.Setup(p => p.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(newest);
            glucose.Setup(p => p.PublishSensorGlucoseAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<SensorGlucose> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));

            var treatments = new Mock<ITreatmentPublisher>();
            treatments.Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(newest);
            treatments.Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<SyncDataType>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(newest);
            treatments.Setup(p => p.PublishBolusesAsync(It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<Bolus> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            treatments.Setup(p => p.PublishCarbIntakesAsync(It.IsAny<IEnumerable<CarbIntake>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<CarbIntake> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            treatments.Setup(p => p.PublishBGChecksAsync(It.IsAny<IEnumerable<BGCheck>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<BGCheck> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            treatments.Setup(p => p.PublishBasalInjectionsAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<BasalInjection> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            treatments.Setup(p => p.PublishBolusCalculationsAsync(It.IsAny<IEnumerable<BolusCalculation>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<BolusCalculation> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));

            var metadata = new Mock<IMetadataPublisher>();
            metadata.Setup(p => p.PublishNotesAsync(It.IsAny<IEnumerable<Note>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<Note> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            var device = new Mock<IDevicePublisher>();
            device.Setup(p => p.PublishDeviceEventsAsync(It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<DeviceEvent> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(glucose.Object);
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            publisher.Setup(p => p.Metadata).Returns(metadata.Object);
            publisher.Setup(p => p.Device).Returns(device.Object);
            publisher.Setup(p => p.Copied).Returns(this);
            publisher.Setup(p => p.State).Returns(_state);

            var service = new NocturneRemoteConnectorService(
                new HttpClient(Remote),
                Mock.Of<IConnectorServerResolver<NocturneRemoteConnectorConfiguration>>(),
                NullLogger<NocturneRemoteConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                _lookups,
                Mock.Of<ITenantAccessor>(),
                Time,
                publisher.Object);
            return service.SyncDataAsync(
                request ?? new SyncRequest { DataTypes = [type] },
                new NocturneRemoteConnectorConfiguration { Url = "https://remote.example", AccessToken = "token", MaxCount = PageSize },
                CancellationToken.None);
        }
    }

    /// <summary>A remote with one collection, which lists and finds records as the V4 API does.</summary>
    private sealed class FakeRemote(string endpoint) : HttpMessageHandler
    {
        public Dictionary<string, DateTime> Records { get; } = [];

        /// <summary>Records found by id and not listed.</summary>
        public HashSet<string> Hidden { get; } = [];

        public DateTime VisibleFrom { get; set; } = DateTime.MinValue;

        public HttpStatusCode? LookupStatus { get; set; }

        public Dictionary<string, HttpStatusCode> Failing { get; } = [];

        public List<string> Lookups { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath != endpoint && uri.AbsolutePath.StartsWith(endpoint + "/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(Lookup(uri.AbsolutePath[(endpoint.Length + 1)..])) { Content = Json("{}") });

            var query = HttpUtility.ParseQueryString(uri.Query);
            var limit = int.Parse(query["limit"]!, CultureInfo.InvariantCulture);
            var offset = int.Parse(query["offset"] ?? "0", CultureInfo.InvariantCulture);
            var from = Bound(query["from"]) ?? DateTime.MinValue;
            var to = Bound(query["to"]) ?? DateTime.MaxValue;
            var page = uri.AbsolutePath != endpoint
                ? []
                : Records.Where(r => r.Value >= VisibleFrom && r.Value >= from && r.Value <= to)
                    .OrderByDescending(r => r.Value).Skip(offset).Take(limit)
                    .Select(r => new { id = r.Key, timestamp = r.Value }).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = Json(JsonSerializer.Serialize(new { data = page, pagination = new { limit, offset } })),
            });
        }

        private HttpStatusCode Lookup(string id)
        {
            Lookups.Add(id);
            if (Failing.TryGetValue(id, out var failure))
                return failure;

            return LookupStatus
                ?? (Hidden.Contains(id) || (Records.TryGetValue(id, out var at) && at >= VisibleFrom)
                    ? HttpStatusCode.OK
                    : HttpStatusCode.NotFound);
        }

        private static DateTime? Bound(string? value) =>
            value is null ? null : DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

        private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
    }
}
