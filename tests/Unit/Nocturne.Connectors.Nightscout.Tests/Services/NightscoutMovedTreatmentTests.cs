using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// A stored treatment that the catch-up's window did not serve is asked for at any date before it is deleted: one the
/// source holds at another time moves there, and one it cannot be shown to have lost stays.
/// </summary>
public class NightscoutMovedTreatmentTests
{
    private const string Canary = "aaaaaaaaaaaaaaaaaaaaaaa1";
    private const string Subject = "aaaaaaaaaaaaaaaaaaaaaaa2";

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset StoredAt = Now.AddHours(-2);

    /// <summary>A find by <c>_id</c> as a string, or by a client key from the first date on.</summary>
    private static bool SearchesEveryDate(string query) =>
        query.Contains("find[_id][$in]", StringComparison.Ordinal)
        || query.Contains("find[created_at][$gte]=1970-01-01", StringComparison.Ordinal);

    [Theory]
    [InlineData("15.0.6", -12)]
    [InlineData("15.0.8", -12)]
    [InlineData("15.0.6", -18)]
    [InlineData("15.0.8", -18)]
    [InlineData("15.0.6", -4000)]
    [InlineData("15.0.8", -4000)]
    [InlineData("15.0.8", 20)]
    public async Task A_treatment_moved_out_of_the_window_is_stored_at_its_new_time(string version, int hours)
    {
        var harness = new Harness(version);
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddHours(hours)));

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Store[Subject].Should().Be(StoredAt.AddHours(hours).UtcDateTime);
        harness.Deleted.Should().BeEmpty();
        harness.Upstream.Writes.Should().BeEmpty();
    }

    /// <summary>A sync with an end date deletes nothing, so the row waits for the catch-up, which reads the new time.</summary>
    [Fact]
    public async Task A_treatment_moved_past_the_end_of_a_ranged_sync_follows_in_the_catch_up_after_it()
    {
        var harness = new Harness();
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t => MoveTo(t, Now.AddMinutes(-1)));

        await harness.SyncAsync(new SyncRequest
        {
            From = Now.UtcDateTime.AddHours(-6),
            To = Now.UtcDateTime.AddHours(-1),
            DataTypes = [SyncDataType.CarbIntake],
        });
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);

        await harness.SyncAsync();
        harness.Store[Subject].Should().Be(Now.UtcDateTime.AddMinutes(-1));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>An <c>_id</c> an older release kept as a string, which a plain find casts and does not match.</summary>
    [Fact]
    public async Task A_moved_treatment_under_a_string_id_is_found()
    {
        var harness = new Harness("15.0.6");
        harness.AddBoth(Subject, asObjectId: false);
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddDays(-10)));

        await harness.SyncAsync();

        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>The source keeps a treatment Nocturne sent under an <c>_id</c> of its own, with the stored key as <c>identifier</c>.</summary>
    [Fact]
    public async Task A_moved_treatment_stored_under_the_key_write_back_sent_is_found_by_its_identifier()
    {
        const string upstreamId = "bbbbbbbbbbbbbbbbbbbbbbb1";
        var harness = new Harness();
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.Add(upstreamId, StoredAt.AddDays(-10), t =>
        {
            Carbs(t);
            t["identifier"] = Subject;
        });

        await harness.SyncAsync();

        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
        harness.Store.Should().NotContainKey(upstreamId);
        harness.Deleted.Should().BeEmpty();
    }

    /// <summary>The searches of every date are shared, so their number follows the groups of five and not the treatments.</summary>
    [Theory]
    [InlineData(1, 3)]
    [InlineData(5, 3)]
    [InlineData(6, 6)]
    [InlineData(10, 6)]
    public async Task Treatments_the_source_deleted_are_deleted_in_one_sync_for_a_limited_number_of_searches(int missing, int searches)
    {
        var harness = new Harness();
        for (var i = 0; i < 50; i++)
            harness.AddBoth($"cccccccccccccccccccc{i:x4}");
        string[] gone = [.. Enumerable.Range(0, missing).Select(i => $"dddddddddddddddddddd{i:x4}")];
        foreach (var id in gone)
            harness.Store[id] = StoredAt.UtcDateTime;

        await harness.SyncAsync();

        harness.Deleted.Should().BeEquivalentTo(gone);
        harness.Upstream.IdReads.Count(SearchesEveryDate).Should().Be(searches);
    }

    [Fact]
    public async Task A_sync_with_nothing_missing_looks_nothing_up()
    {
        var harness = new Harness();
        harness.AddBoth(Subject);

        await harness.SyncAsync();

        harness.Upstream.IdReads.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task A_treatment_stays_while_its_lookup_is_refused_and_goes_once_it_is_answered(HttpStatusCode status)
    {
        var harness = new Harness();
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.IdReadAnswer = status;

        await harness.SyncAsync();
        harness.Upstream.IdReads.Should().NotBeEmpty();
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.IdReadAnswer = null;
        await harness.SyncAsync();
        harness.Deleted.Should().Equal(Subject);
    }

    [Fact]
    public async Task A_treatment_stays_while_only_the_search_of_every_date_fails()
    {
        var harness = new Harness();
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.FailsWithBadGateway = SearchesEveryDate;

        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Upstream.IdReads.Should().Contain(q => SearchesEveryDate(q));
        harness.Deleted.Should().BeEmpty();

        harness.Upstream.FailsWithBadGateway = null;
        await harness.SyncAsync();
        harness.Deleted.Should().Equal(Subject);
    }

    /// <summary>The source answers the search with treatments that were not asked for, which proves nothing.</summary>
    [Fact]
    public async Task A_treatment_stays_when_the_source_ignores_the_id_in_a_search_of_every_date()
    {
        var harness = new Harness();
        harness.Store[Subject] = StoredAt.UtcDateTime;
        harness.Upstream.IgnoresIds = SearchesEveryDate;

        (await harness.SyncAsync()).Success.Should().BeTrue();

        harness.Deleted.Should().BeEmpty();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
        harness.Republished.Should().BeEmpty();
    }

    [Fact]
    public async Task A_moved_treatment_that_cannot_be_read_keeps_its_row()
    {
        var harness = new Harness();
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t =>
        {
            t["boluscalc"] = "synthetic text";
            MoveTo(t, StoredAt.AddDays(-10));
        });

        await harness.SyncAsync();

        harness.Deleted.Should().BeEmpty();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
    }

    /// <summary>The row stays at its old time until the store takes the new one, which the next sync offers again.</summary>
    [Fact]
    public async Task A_moved_treatment_the_store_refuses_is_offered_again_by_the_next_sync()
    {
        var harness = new Harness { Refuses = Subject };
        harness.AddBoth(Subject);
        harness.Upstream.Edit(Subject, t => MoveTo(t, StoredAt.AddDays(-10)));

        (await harness.SyncAsync()).Success.Should().BeFalse();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime);
        harness.Deleted.Should().BeEmpty();

        harness.Refuses = null;
        (await harness.SyncAsync()).Success.Should().BeTrue();
        harness.Store[Subject].Should().Be(StoredAt.UtcDateTime.AddDays(-10));
    }

    private static void Carbs(JsonObject treatment)
    {
        treatment["eventType"] = "Carb Correction";
        treatment["carbs"] = 12;
        treatment["enteredBy"] = "Loop";
    }

    private static void MoveTo(JsonObject treatment, DateTimeOffset at) =>
        treatment["created_at"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// A source and a store that hold a treatment of ten minutes ago, which the crawl serves. The last full check was
    /// 20 minutes ago, so a catch-up reads back a little over 12 hours.
    /// </summary>
    private sealed class Harness
    {
        private readonly NightscoutLookups _lookups = new();
        private readonly InMemoryConnectorStateStore _state = new();
        private readonly NightscoutConnectorConfiguration _config = new()
        {
            Url = $"https://{Guid.NewGuid():N}.ns.example",
            ApiSecret = "secret",
        };

        public Harness(string version = "15.0.8")
        {
            Upstream = new FakeNightscoutTreatments(version) { Now = Now };
            _state.Resume["TreatmentsFullReconcile"] = Now.UtcDateTime.AddMinutes(-20);
            Upstream.Add(Canary, Now.AddMinutes(-10), Carbs);
            Store[Canary] = Now.UtcDateTime.AddMinutes(-10);
        }

        public FakeNightscoutTreatments Upstream { get; }

        /// <summary>The time of each stored treatment, by the id it is stored under.</summary>
        public Dictionary<string, DateTime> Store { get; } = new(StringComparer.Ordinal);

        public List<string> Deleted { get; } = [];

        /// <summary>The ids whose stored time a recent publish changed.</summary>
        public List<string> Republished { get; } = [];

        /// <summary>The id of the treatment the store refuses.</summary>
        public string? Refuses { get; set; }

        /// <summary>A treatment of two hours ago that the source and the store both hold.</summary>
        public void AddBoth(string id, bool asObjectId = true)
        {
            Upstream.Add(id, StoredAt, Carbs, asObjectId);
            Store[id] = StoredAt.UtcDateTime;
        }

        public Task<SyncResult> SyncAsync(SyncRequest? request = null) =>
            NewService().SyncDataAsync(
                request ?? new SyncRequest { From = Now.UtcDateTime.AddMinutes(-5), DataTypes = [SyncDataType.CarbIntake] },
                _config, CancellationToken.None);

        private bool TryWrite(IEnumerable<Treatment> batch)
        {
            var treatments = batch.ToList();
            if (treatments.Any(t => t.Id == Refuses))
                return false;

            foreach (var treatment in treatments)
            {
                var id = treatment.UpstreamIdentifier is { } key && Store.ContainsKey(key) ? key : treatment.Id!;
                var at = DateTimeOffset.Parse(treatment.CreatedAt!, CultureInfo.InvariantCulture).UtcDateTime;
                if (Store.TryGetValue(id, out var stored) && stored == at)
                    continue;
                Store[id] = at;
                Republished.Add(id);
            }

            return true;
        }

        private NightscoutConnectorService NewService()
        {
            var treatments = new Mock<ITreatmentPublisher>();
            treatments
                .Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Now.UtcDateTime.AddMinutes(-10));
            treatments
                .Setup(p => p.PublishTreatmentsAsync(
                    It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) => TryWrite(batch));
            treatments
                .Setup(p => p.PublishRecentTreatmentsAsync(
                    It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) =>
                    TryWrite(batch) ? batch.Count() : (int?)null);
            treatments
                .Setup(p => p.GetStoredTreatmentIdsAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, DateTime from, DateTime to, CancellationToken _) =>
                    Store.Where(s => s.Value >= from && s.Value <= to).ToDictionary(s => s.Key, s => s.Value));
            treatments
                .Setup(p => p.GetOpenSpanTreatmentsAsync(
                    It.IsAny<string>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            treatments
                .Setup(p => p.DeleteTreatmentsAsync(
                    It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, IReadOnlySet<string> ids, CancellationToken _) =>
                {
                    foreach (var id in ids)
                        Store.Remove(id);
                    Deleted.AddRange(ids);
                    return ids.Count;
                });

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
            publisher.Setup(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
            publisher.Setup(p => p.State).Returns(_state);

            var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
            registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

            return new NightscoutConnectorService(
                new HttpClient(Upstream, disposeHandler: false),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                registration.Object,
                _lookups,
                SettableTenantAccessor.Resolved(),
                new FakeTimeProvider(Now),
                publisher.Object);
        }
    }
}
