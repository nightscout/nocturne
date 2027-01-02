using System.Data.Common;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="SourceOwnedDataRepository"/> on PostgreSQL under the runtime role and Row Level
/// Security: a purge and a release run as the scope's tenant reach none of another tenant's rows of
/// the same source, and a source's stats count each row either handle names once, off indexes.
/// </summary>
[Trait("Category", "Integration")]
public class SourceOwnedDataRepositoryPostgresTests(SourceOwnedDataRepositoryPostgresTests.Database database)
    : IClassFixture<SourceOwnedDataRepositoryPostgresTests.Database>
{
    private const string Source = "loop-connector";
    private const string OtherSource = "other-connector";

    public sealed class Database() : MigratedDatabase("source_owned_data_repo");

    private NocturneDbContext Context(Guid tenant) => Context(tenant, []);

    private NocturneDbContext Context(Guid tenant, params IInterceptor[] interceptors) =>
        TestContexts.Context(database.AppConnectionString, tenant, interceptors);

    /// <summary>The queries a context runs, with their parameters.</summary>
    private sealed class QueryCapture : DbCommandInterceptor
    {
        public List<(string Sql, NpgsqlParameter[] Parameters)> Queries { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Queries.Add((command.CommandText, [.. command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone())]));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private SourceOwnedDataRepository Repository(Guid scope) =>
        new(new SuppliedContextFactory(() => Context(scope)), User(), Mock.Of<IStatusOverrideKeeper>());

    private async Task<Guid> InsertTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"source-{tenant:N}", "source-owned-data-test");
        return tenant;
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = await InsertTenantAsync();
        await using var db = Context(tenant);
        db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = $"bolus-{tenant:N}",
            DataSource = Source, Timestamp = DateTime.UtcNow, Insulin = 1,
        });
        db.BasalInjections.Add(new BasalInjectionEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = Source, Timestamp = DateTime.UtcNow, Units = 10,
        });
        db.BasalInjections.Add(new BasalInjectionEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = OtherSource, Timestamp = DateTime.UtcNow, Units = 10,
        });
        db.PumpSnapshots.Add(new PumpSnapshotEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = Source, Timestamp = DateTime.UtcNow,
        });
        db.UploaderSnapshots.Add(new UploaderSnapshotEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = Source, Timestamp = DateTime.UtcNow,
        });
        db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, Source = Source,
            Category = "PumpMode", State = "Automatic", StartTimestamp = DateTime.UtcNow,
        });
        db.TherapySettings.Add(new TherapySettingsEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = Source, Timestamp = DateTime.UtcNow,
            ProfileName = "Day",
        });
        db.SitePlacements.Add(new SitePlacementEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            DataSource = Source,
            Timestamp = DateTime.UtcNow,
            Kind = nameof(SitePlacementKind.InfusionSite),
            BodySite = nameof(BodySite.BackLeftButtock),
        });
        await db.SaveChangesAsync();
        return tenant;
    }

    /// <summary>Counts the connections contexts open, each of which writes the session.</summary>
    private sealed class OpenCount : DbConnectionInterceptor
    {
        public int Opened { get; private set; }

        public int Open { get; private set; }

        public override Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Opened++;
            Open++;
            return Task.CompletedTask;
        }

        public override Task ConnectionClosedAsync(DbConnection connection, ConnectionEndEventData eventData)
        {
            Open--;
            return Task.CompletedTask;
        }
    }

    public static TheoryData<string, Func<INocturneDbContextFactory, Task>> ReadsOfSeveralQueries()
    {
        var now = DateTime.UtcNow;
        SourceOwnedDataRepository Sources(INocturneDbContextFactory contexts) =>
            new(contexts, User(), Mock.Of<IStatusOverrideKeeper>());
        DeviceEventRepository Events(INocturneDbContextFactory contexts) =>
            new(contexts, Mock.Of<IDuplicateLinker>(), User(), NullLogger<DeviceEventRepository>.Instance);
        return new()
        {
            { "buckets", c => Sources(c).BucketsAsync(now.AddDays(-1), now, default) },
            { "writer buckets", c => Sources(c).WriterBucketsAsync(now.AddDays(-1), now, shownOnly: true, default) },
            { "rows by data source", c => Sources(c).HoldsRowsByDataSourceAsync("nobody", default) },
            { "rows by handle", c => Sources(c).HoldsRowsAsync("nobody", default) },
            { "stats", c => Sources(c).StatsBySourceAsync(Source, now, default) },
            { "latest treatment", c => Sources(c).LatestTreatmentTimestampAsync(Source, default) },
            { "demo data", c => new DemoDataPurgeRepository(
                c, TimeProvider.System, Mock.Of<IServiceScopeFactory>(), Mock.Of<IStatusOverrideKeeper>()).HoldsDataAsync(default) },
            { "last modified", c => new CollectionLastModifiedReader(c).LastModifiedAsync("treatments", default) },
            { "latest event by type", c => Events(c).GetLatestByEventTypesAsync([DeviceEventType.SiteChange], null, null) },
            { "events since", c => Events(c).CountByEventTypesSinceAsync([DeviceEventType.SiteChange], now.AddDays(-30)) },
            { "latest event as of a time", c => Events(c).GetLatestOfAnyTypeAsync([DeviceEventType.SiteChange], now) },
        };
    }

    /// <summary>
    /// Twelve site changes, then nine events of another kind: enough that the latest site change is found through the
    /// groups of the later events, in a transaction planned for them.
    /// </summary>
    private async Task SeedDeviceEventsAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        var start = DateTime.UtcNow.AddDays(-10);
        db.DeviceEvents.AddRange(Enumerable.Range(0, 21).Select(i => new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = $"event-{i}", Timestamp = start.AddHours(i),
            EventType = i < 12 ? nameof(DeviceEventType.SiteChange) : nameof(DeviceEventType.SensorStart), DataSource = Source,
        }));
        await db.SaveChangesAsync();
    }

    [Theory]
    [MemberData(nameof(ReadsOfSeveralQueries))]
    public async Task AReadOfSeveralQueriesOpensOneConnection(string read, Func<INocturneDbContextFactory, Task> run)
    {
        var tenant = await SeedTenantAsync();
        await SeedDeviceEventsAsync(tenant);
        var opens = new OpenCount();
        var queries = new QueryCapture();

        await run(new SuppliedContextFactory(() => Context(tenant, opens, queries)));

        queries.Queries.Should().HaveCountGreaterThan(1, "{0} is several queries", read);
        opens.Opened.Should().Be(1);
    }

    [Fact]
    public async Task CountingASourceHoldsAConnectionForItsTablesButNotWhileTheOverrideKeeperReads()
    {
        const string device = "openaps://rig";
        var tenant = await SeedTenantAsync();
        var now = DateTime.UtcNow;
        var spans = new List<Guid>();
        await using (var db = Context(tenant))
        {
            foreach (var (key, start) in new[] { ("status-1", now.AddHours(-1)), ("status-2", now.AddDays(-2)), ("status-3", now.AddMinutes(-5)) })
            {
                db.ApsSnapshots.Add(new ApsSnapshotEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = key, DataSource = Source, Device = device,
                    AidAlgorithm = "OpenAps", Timestamp = start,
                });
                spans.Add(Guid.CreateVersion7());
                db.StateSpans.Add(new StateSpanEntity
                {
                    Id = spans[^1], TenantId = tenant, LegacyId = key, Source = device,
                    Category = nameof(StateSpanCategory.Override), State = "Custom", StartTimestamp = start,
                });
            }

            await db.SaveChangesAsync();
        }

        var opens = new OpenCount();
        var atKeeper = (Open: -1, Opened: -1);
        var keeper = new Mock<IStatusOverrideKeeper>();
        keeper.Setup(k => k.CountUnheldAsync(
                It.IsAny<OpenedStatusOverrides>(), It.IsAny<RecordSelector>(), It.IsAny<CancellationToken>()))
            .Callback(() => atKeeper = (opens.Open, opens.Opened))
            .ReturnsAsync(2);
        SourceOwnedDataRepository Counting() => new(new SuppliedContextFactory(() => Context(tenant, opens)), User(), keeper.Object);

        var counts = await Counting().CountsBySourceAsync(Source, CancellationToken.None);

        atKeeper.Open.Should().Be(0);
        opens.Opened.Should().Be(atKeeper.Opened + 1);

        opens = new OpenCount();
        keeper.Invocations.Clear();
        var spanStats = (await Counting().StatsBySourceAsync(Source, now.AddHours(-24), CancellationToken.None))
            .Single(s => s.DataType == SourceDataTypes.StateSpans);

        keeper.Invocations.Should().BeEmpty("the keeper reads per span, and every status read asks for the stats");
        opens.Opened.Should().Be(1);
        spanStats.Count.Should().Be(counts[SourceDataTypes.StateSpans] + 1, "the stats count the span another status holds too");
        spanStats.Oldest.Should().BeCloseTo(now.AddDays(-2), TimeSpan.FromMilliseconds(1));
        await using (var db = Context(tenant))
        {
            await db.StateSpans.Where(s => spans.Contains(s.Id)).ExecuteDeleteAsync();
        }

        var withNoneOpened = (await Counting().StatsBySourceAsync(Source, now.AddHours(-24), CancellationToken.None))
            .Single(s => s.DataType == SourceDataTypes.StateSpans);
        (spanStats.Count, spanStats.CountLast24Hours)
            .Should().Be((withNoneOpened.Count + 3, withNoneOpened.CountLast24Hours + 2));
    }

    [Fact]
    public async Task HoldingRowsIsReadByTheDataSourceAloneAndForTheScopesTenantOnly()
    {
        var holder = await SeedTenantAsync();
        var empty = await InsertTenantAsync();
        var deviceOnly = await InsertTenantAsync();
        var activityOnly = await InsertTenantAsync();
        await using (var db = Context(deviceOnly))
        {
            db.HeartRates.Add(new HeartRateEntity
            {
                Id = Guid.CreateVersion7(), TenantId = deviceOnly, Device = Source, Timestamp = DateTime.UtcNow.AddDays(-90), Bpm = 60,
            });
            await db.SaveChangesAsync();
        }

        await using (var db = Context(activityOnly))
        {
            db.HeartRates.Add(new HeartRateEntity
            {
                Id = Guid.CreateVersion7(), TenantId = activityOnly, DataSource = Source, Timestamp = DateTime.UtcNow.AddDays(-90), Bpm = 60,
            });
            await db.SaveChangesAsync();
        }

        (await Repository(holder).HoldsRowsByDataSourceAsync(Source, CancellationToken.None)).Should().BeTrue();
        (await Repository(holder).HoldsRowsByDataSourceAsync("never-written", CancellationToken.None)).Should().BeFalse();
        (await Repository(empty).HoldsRowsByDataSourceAsync(Source, CancellationToken.None)).Should().BeFalse();
        (await Repository(deviceOnly).HoldsRowsByDataSourceAsync(Source, CancellationToken.None)).Should().BeFalse();
        (await Repository(activityOnly).HoldsRowsByDataSourceAsync(Source, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task APurgeAsTenantADeletesNothingOfTenantB()
    {
        var a = await SeedTenantAsync();
        var b = await SeedTenantAsync();

        var result = await Repository(a).SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);
        await Repository(a).AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        result.DeletedCounts.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            [SourceDataTypes.Boluses] = 1,
            [SourceDataTypes.BasalInjections] = 1,
            [SourceDataTypes.DeviceStatus] = 2,
            [SourceDataTypes.StateSpans] = 1,
            [SourceDataTypes.Profiles] = 1,
        });
        (await Repository(a).CountsBySourceAsync(Source, CancellationToken.None)).Should().BeEmpty();
        (await Repository(b).CountsBySourceAsync(Source, CancellationToken.None)).Should().BeEquivalentTo(
            new Dictionary<string, long>
            {
                [SourceDataTypes.Boluses] = 1,
                [SourceDataTypes.BasalInjections] = 1,
                [SourceDataTypes.DeviceStatus] = 2,
                [SourceDataTypes.StateSpans] = 1,
                [SourceDataTypes.Profiles] = 1,
            });
        await using (var db = Context(b))
        {
            (await db.Boluses.IgnoreQueryFilters().SingleAsync()).DeletedAt.Should().BeNull();
            (await db.BasalInjections.IgnoreQueryFilters().ToListAsync()).Should().OnlyContain(e => e.DeletedAt == null);
            (await db.PumpSnapshots.IgnoreQueryFilters().SingleAsync()).DeletedAt.Should().BeNull();
            (await db.UploaderSnapshots.IgnoreQueryFilters().SingleAsync()).DeletedAt.Should().BeNull();
            (await db.SitePlacements.IgnoreQueryFilters().SingleAsync()).DeletedAt.Should().BeNull();
        }
        await using (var db = Context(a))
        {
            var bolus = await db.Boluses.IgnoreQueryFilters().SingleAsync();
            bolus.DeletedAt.Should().NotBeNull();
            db.Entry(bolus).Property<bool>("DeletedByUser").CurrentValue.Should().BeFalse("the release lifts the user tombstone so the source may send the record again");

            var injections = await db.BasalInjections.IgnoreQueryFilters().ToListAsync();
            injections.Single(e => e.DataSource == Source).DeletedAt.Should().NotBeNull();
            injections.Single(e => e.DataSource == OtherSource).DeletedAt.Should().BeNull("another source's rows stay");
            (await db.PumpSnapshots.IgnoreQueryFilters().SingleAsync()).DeletedAt.Should().NotBeNull();
            (await db.UploaderSnapshots.IgnoreQueryFilters().SingleAsync()).DeletedAt.Should().NotBeNull();
            (await db.SitePlacements.IgnoreQueryFilters().SingleAsync()).DeletedAt.Should().NotBeNull(
                "a placement goes with its source but is no data type of its own, so it is in no count");
            foreach (var entity in new object[] { injections.Single(e => e.DataSource == Source), await db.PumpSnapshots.IgnoreQueryFilters().SingleAsync(), await db.UploaderSnapshots.IgnoreQueryFilters().SingleAsync() })
                db.Entry(entity).Property("DeletedByUser").CurrentValue.Should().Be(false);
        }
    }

    private static readonly DateTime AlarmDay = new(2026, 7, 20, 0, 0, 0, DateTimeKind.Utc);

    private static SystemEvent Alarm(string id, string source = Source, int hour = 12, string code = "sent") => new()
    {
        EventType = SystemEventType.Alarm,
        Category = SystemEventCategory.Pump,
        Code = code,
        Mills = new DateTimeOffset(AlarmDay.AddHours(hour)).ToUnixTimeMilliseconds(),
        Source = source,
        OriginalId = id,
    };

    /// <remarks>As a connector's sync writes them, with no person behind the write.</remarks>
    private async Task SendAlarmsAsync(Guid tenant, params SystemEvent[] alarms) =>
        await new SystemEventRepository(new SuppliedContextFactory(() => Context(tenant, new MutationAuditInterceptor())))
            .BulkUpsertAsync(alarms);

    private async Task<List<string>> AlarmsAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.SystemEvents.OrderBy(e => e.OriginalId).Select(e => e.Source + " " + e.OriginalId + " " + e.Code).ToListAsync();
    }

    [Fact]
    public async Task APurgeDeletesTheAlarmsOfItsSourceAndHoldsThemAgainstTheNextSync()
    {
        var tenant = await InsertTenantAsync();
        var other = await InsertTenantAsync();
        foreach (var each in new[] { tenant, other })
            await SendAlarmsAsync(each, Alarm("loop_1"), Alarm("loop_2"), Alarm("other_1", OtherSource));
        var selector = RecordSelector.ForSource(Source);

        (await Repository(tenant).CountsBySourceAsync(Source, CancellationToken.None))
            .Should().Equal(new Dictionary<string, long> { [SourceDataTypes.DeviceAlarms] = 2 });
        (await Repository(tenant).SoftDeleteAsync(selector, CancellationToken.None)).DeletedCounts
            .Should().Equal(new Dictionary<string, long> { [SourceDataTypes.DeviceAlarms] = 2 });
        await SendAlarmsAsync(tenant, Alarm("loop_1", code: "again"), Alarm("loop_3"));

        (await AlarmsAsync(tenant)).Should().Equal("loop-connector loop_3 sent", "other-connector other_1 sent");
        (await AlarmsAsync(other)).Should().Equal(
            "loop-connector loop_1 sent", "loop-connector loop_2 sent", "other-connector other_1 sent");
        await using var db = Context(tenant);
        (await db.MutationAuditLog.Where(a => a.Action == "bulk_delete").Select(a => a.EntityType).ToListAsync())
            .Should().Equal("SystemEvent");
        (await Repository(tenant).PersonChangesAsync(selector, CancellationToken.None)).Deleted.Should().Be(2);
    }

    [Fact]
    public async Task AReleaseLetsTheNextSyncBringTheAlarmsOfItsSourceBack()
    {
        var tenant = await InsertTenantAsync();
        await SendAlarmsAsync(tenant, Alarm("loop_1"), Alarm("other_1", OtherSource));
        foreach (var source in new[] { Source, OtherSource })
            await Repository(tenant).SoftDeleteAsync(RecordSelector.ForSource(source), CancellationToken.None);

        await Repository(tenant).AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);
        (await AlarmsAsync(tenant)).Should().BeEmpty();
        await SendAlarmsAsync(tenant, Alarm("loop_1", code: "again"), Alarm("other_1", OtherSource, code: "again"));

        (await AlarmsAsync(tenant)).Should().Equal("loop-connector loop_1 again");
    }

    [Fact]
    public async Task APartOfASourceTakesTheAlarmsFromItsStartWithoutTheKeptIds()
    {
        var tenant = await InsertTenantAsync();
        await SendAlarmsAsync(tenant,
            Alarm("a_early", hour: 11), Alarm("a_at", hour: 12), Alarm("b_late", hour: 13), Alarm("c_late", hour: 13),
            Alarm("a_next", hour: 30));
        RecordSelector Part(KeptIds kept) => RecordSelector.ForSource(
            Source, new SourcePart(AlarmDay.AddHours(12), new Dictionary<Type, KeptIds> { [typeof(SystemEvent)] = kept }));

        (await Repository(tenant).DaysOfIdsAsync(Source, typeof(SystemEvent), "a_", CancellationToken.None))
            .Should().BeEquivalentTo([AlarmDay, AlarmDay.AddDays(1)]);
        (await Repository(tenant).HoldsAsync(Part(new() { Only = ["d_"] }), typeof(SystemEvent), CancellationToken.None)).Should().BeFalse();
        await Repository(tenant).SoftDeleteAsync(Part(new() { Prefixes = ["b_"], Ids = ["c_late"] }), CancellationToken.None);

        (await AlarmsAsync(tenant)).Select(row => row.Split(' ')[1]).Should().Equal("a_early", "b_late", "c_late");
    }

    /// <summary>
    /// One decomposed status: an extras row, and a snapshot from each source given, in the order APS,
    /// pump, uploader. A null source leaves that snapshot out.
    /// </summary>
    private async Task<Guid> SeedStatusAsync(Guid tenant, params string?[] sources)
    {
        var correlationId = Guid.CreateVersion7();
        var timestamp = DateTime.UtcNow.AddMinutes(-Random.Shared.Next(1, 600));
        await using var db = Context(tenant);
        db.DeviceStatusExtras.Add(new DeviceStatusExtrasEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            CorrelationId = correlationId,
            Timestamp = timestamp,
            ExtrasJson = """{"xdripjs":{"state":6}}""",
        });
        if (sources.ElementAtOrDefault(0) is not null)
        {
            db.ApsSnapshots.Add(new ApsSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                CorrelationId = correlationId,
                DataSource = sources[0],
                AidAlgorithm = "OpenAps",
                Timestamp = timestamp,
            });
        }
        if (sources.ElementAtOrDefault(1) is not null)
        {
            db.PumpSnapshots.Add(new PumpSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                CorrelationId = correlationId,
                DataSource = sources[1],
                Timestamp = timestamp,
            });
        }
        if (sources.ElementAtOrDefault(2) is not null)
        {
            db.UploaderSnapshots.Add(new UploaderSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                CorrelationId = correlationId,
                DataSource = sources[2],
                Timestamp = timestamp,
            });
        }
        await db.SaveChangesAsync();
        return correlationId;
    }

    /// <summary>The correlation ids of the statuses the v1 and v3 devicestatus reads serve.</summary>
    private async Task<IReadOnlyList<Guid>> ServedStatusesAsync(Guid tenant) =>
        [.. (await new DeviceStatusGroupRepository(new SuppliedContextFactory(() => Context(tenant)), NullLogger<DeviceStatusGroupRepository>.Instance)
                .GetAsync(from: null, to: null, device: null, limit: 100, offset: 0, descending: true))
            .Select(g => g.Extras!.CorrelationId)];

    [Fact]
    public async Task APurgeDeletesTheExtrasOfEveryStatusItLeavesWithNoLiveSnapshot()
    {
        var tenant = await InsertTenantAsync();
        var other = await InsertTenantAsync();
        var purged = await SeedStatusAsync(tenant, Source, Source, Source);
        var apsOnly = await SeedStatusAsync(tenant, Source);
        var otherSources = await SeedStatusAsync(tenant, OtherSource, OtherSource, OtherSource);
        var keptByAps = await SeedStatusAsync(tenant, OtherSource, Source);
        var keptByPump = await SeedStatusAsync(tenant, Source, OtherSource);
        var keptByUploader = await SeedStatusAsync(tenant, Source, Source, OtherSource);
        var unsnapshotted = await SeedStatusAsync(tenant);
        var uploaderOnly = await SeedStatusAsync(tenant, null, null, Source);
        var pumpOnly = await SeedStatusAsync(tenant, null, Source);
        var otherTenants = await SeedStatusAsync(other, Source, Source, Source);

        var result = await Repository(tenant).SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        (await ServedStatusesAsync(tenant)).Should().BeEquivalentTo([otherSources, keptByAps, keptByPump, keptByUploader, unsnapshotted]);
        (await ServedStatusesAsync(other)).Should().Equal(otherTenants);
        result.DeletedCounts.Should().Equal(new Dictionary<string, long> { [SourceDataTypes.DeviceStatus] = 10 });
        await using var db = Context(tenant);
        var extras = await db.DeviceStatusExtras.IgnoreQueryFilters().ToDictionaryAsync(e => e.CorrelationId);
        extras[purged].DeletedAt.Should().NotBeNull();
        extras[apsOnly].DeletedAt.Should().NotBeNull();
        extras[uploaderOnly].DeletedAt.Should().NotBeNull();
        extras[pumpOnly].DeletedAt.Should().NotBeNull();
        extras[keptByAps].DeletedAt.Should().BeNull("another source's live APS snapshot keeps the status live");
        extras[keptByPump].DeletedAt.Should().BeNull("another source's live pump snapshot keeps the status live");
        extras[keptByUploader].DeletedAt.Should().BeNull("another source's live uploader snapshot keeps the status live");
        db.Entry(extras[purged]).Property<bool>("DeletedByUser").CurrentValue.Should().BeTrue(
            "a user's purge holds the extras against a re-upload as it holds the snapshots");
        extras[purged].SysUpdatedAt.Should().BeAfter(extras[unsnapshotted].SysUpdatedAt,
            "a v3 history client learns of the delete through the stamp");
        (await db.MutationAuditLog.CountAsync(a => a.EntityType == nameof(DeviceStatusExtras) && a.Action == "bulk_delete"))
            .Should().Be(1);
    }

    /// <summary>
    /// A purge deletes the source's sensor state reports and announces <see cref="SensorStateReport"/>,
    /// which states the sensor's state to alerts; a purge of another source leaves them. A report is a
    /// row of its status's source as a snapshot is, so a status it alone names has its extras deleted
    /// too. The extras are not announced, since nothing reads them as a record type.
    /// </summary>
    [Fact]
    public async Task APurgeDeletesTheSourcesSensorStateReportsAndAnnouncesThem()
    {
        var tenant = await InsertTenantAsync();
        var snapshotted = await SeedStatusAsync(tenant, Source, Source, Source);
        var reportOnly = await SeedStatusAsync(tenant);
        await using (var db = Context(tenant))
        {
            foreach (var correlationId in new[] { snapshotted, reportOnly })
            {
                db.SensorStateReports.Add(new SensorStateReportEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    CorrelationId = correlationId,
                    DataSource = Source,
                    Device = "CareLink MiniMed 780G",
                    Timestamp = DateTime.UtcNow,
                    State = nameof(Nocturne.Core.Models.Alerts.SensorState.WarmingUp),
                    ReportedField = SensorStateReport.CareLinkField,
                    ReportedValue = "WARM_UP",
                });
            }

            await db.SaveChangesAsync();
        }
        var changes = new RecordingRecordChanges();
        var repository = new SourceOwnedDataRepository(new SuppliedContextFactory(() => Context(tenant)), User(), Mock.Of<IStatusOverrideKeeper>(), changes);

        await repository.SoftDeleteAsync(RecordSelector.ForSource(OtherSource), CancellationToken.None);
        var untouched = changes.Changes.Select(c => c.RecordType).ToList();
        await using (var db = Context(tenant))
            (await db.SensorStateReports.CountAsync()).Should().Be(2);
        await repository.SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        untouched.Should().NotContain(typeof(SensorStateReport));
        var announced = changes.Changes.Select(c => c.RecordType).ToList();
        announced.Should().Contain(typeof(SensorStateReport));
        announced.Should().NotContain(typeof(DeviceStatusExtras));
        await using (var db = Context(tenant))
        {
            (await db.SensorStateReports.CountAsync()).Should().Be(0);
            var extras = await db.DeviceStatusExtras.IgnoreQueryFilters().ToDictionaryAsync(e => e.CorrelationId);
            extras[snapshotted].DeletedAt.Should().NotBeNull();
            extras[reportOnly].DeletedAt.Should().NotBeNull("the status's report is a row of the source");
        }
    }

    [Fact]
    public async Task AfterTheReleaseAPurgedStatusIsStoredAgainWithItsExtras()
    {
        var tenant = await InsertTenantAsync();
        var purged = await SeedStatusAsync(tenant, Source, Source, Source);
        await Repository(tenant).SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);
        var extrasRepository = new DeviceStatusExtrasRepository(
            new SuppliedContextFactory(() => Context(tenant)), User(), NullLogger<DeviceStatusExtrasRepository>.Instance);
        var resent = new DeviceStatusExtras
        {
            CorrelationId = purged,
            Timestamp = DateTime.UtcNow,
            Extras = new Dictionary<string, object?> { ["xdripjs"] = "resent" },
        };
        (await extrasRepository.BulkCreateAsync([resent], WriteOrigin.Live)).Should().BeEmpty(
            "the purge holds the status's extras against a re-upload until the release");

        await Repository(tenant).AllowReimportAsync(RecordSelector.ForSource(Source), CancellationToken.None);
        (await extrasRepository.BulkCreateAsync([resent], WriteOrigin.Live)).Should().ContainSingle();
        await using (var db = Context(tenant))
        {
            db.ApsSnapshots.Add(new ApsSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                CorrelationId = purged,
                DataSource = Source,
                AidAlgorithm = "OpenAps",
                Timestamp = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        (await ServedStatusesAsync(tenant)).Should().Equal(purged);
    }

    private async Task SeedHandlesAsync(Guid tenant, DateTime now)
    {
        await using var db = Context(tenant);
        void Bolus(string? dataSource, string? device, DateTime at, DateTime? deletedAt = null) =>
            db.Boluses.Add(new BolusEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = $"bolus-{Guid.NewGuid():N}",
                DataSource = dataSource, Device = device, Timestamp = at, Insulin = 1, DeletedAt = deletedAt,
            });
        void Glucose(string? dataSource, string? device, DateTime at) =>
            db.SensorGlucose.Add(new SensorGlucoseEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = dataSource, Device = device,
                Timestamp = at, Mgdl = 100,
            });

        Bolus(Source, Source, now.AddHours(-1));
        Bolus(Source, "phone", now.AddDays(-2));
        Bolus(null, Source, now.AddDays(-3));
        Bolus("aaa-connector", Source, now.AddMinutes(-30));
        Bolus("zzz-connector", Source, now.AddDays(-5));
        Bolus(OtherSource, "phone", now);
        Bolus(null, null, now.AddDays(-9));
        Bolus(Source, Source, now.AddDays(-20), deletedAt: now);

        Glucose(Source, Source, now.AddMinutes(-10));
        Glucose(null, Source, now.AddDays(-3));
        Glucose("zzz-connector", Source, now.AddHours(-1));
        Glucose(OtherSource, OtherSource, now.AddDays(-30));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task StatsCountEveryLiveRowEitherHandleNamesOnce()
    {
        var tenant = await InsertTenantAsync();
        var other = await InsertTenantAsync();
        var now = DateTime.UtcNow;
        await SeedHandlesAsync(tenant, now);
        await SeedHandlesAsync(other, now.AddDays(-100));
        var repository = Repository(tenant);

        var stats = await repository.StatsBySourceAsync(Source, now.AddHours(-24), CancellationToken.None);

        var boluses = stats.Single(s => s.DataType == SourceDataTypes.Boluses);
        (boluses.Count, boluses.CountLast24Hours).Should().Be((5, 2));
        boluses.Latest.Should().BeCloseTo(now.AddMinutes(-30), TimeSpan.FromMilliseconds(1));
        var glucose = stats.Single(s => s.DataType == SourceDataTypes.Glucose);
        (glucose.Count, glucose.CountLast24Hours).Should().Be((3, 2));
        glucose.Latest.Should().BeCloseTo(now.AddMinutes(-10), TimeSpan.FromMilliseconds(1));
        glucose.Oldest.Should().BeCloseTo(now.AddDays(-3), TimeSpan.FromMilliseconds(1));
        stats.Where(s => s.DataType is not (SourceDataTypes.Boluses or SourceDataTypes.Glucose))
            .Should().OnlyContain(s => s.Count == 0);
        (await repository.LatestTreatmentTimestampAsync(Source, CancellationToken.None))
            .Should().BeCloseTo(now.AddMinutes(-30), TimeSpan.FromMilliseconds(1));
        (await repository.OldestTreatmentTimestampAsync(Source, CancellationToken.None))
            .Should().BeCloseTo(now.AddDays(-5), TimeSpan.FromMilliseconds(1));
        (await repository.LatestTreatmentTimestampAsync("nobody", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ASourceHasStatsWhenEitherHandleOfALiveRowOfTheTenantNamesIt()
    {
        var tenant = await InsertTenantAsync();
        var other = await InsertTenantAsync();
        var now = DateTime.UtcNow;
        await using (var db = Context(tenant))
        {
            db.Boluses.Add(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = "by-source", DataSource = "by-source", Timestamp = now, Insulin = 1 });
            db.Boluses.Add(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = "deleted", DataSource = "deleted", Timestamp = now, Insulin = 1, DeletedAt = now });
            db.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = "relay", Device = "by-device", Timestamp = now, Mgdl = 100 });
            db.StateSpans.Add(new StateSpanEntity { Id = Guid.CreateVersion7(), TenantId = tenant, Source = "by-span", Category = "PumpMode", State = "Automatic", StartTimestamp = now });
            db.HeartRates.Add(new HeartRateEntity { Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = "by-heart-rate", Timestamp = now, Bpm = 60 });
            db.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectorSource = "by-food", ExternalEntryId = "kept", ConsumedAt = now });
            db.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectorSource = "deleted-food", ExternalEntryId = "gone", ConsumedAt = now, Status = ConnectorFoodEntryStatus.Deleted });
            await db.SaveChangesAsync();
        }

        await using (var db = Context(other))
        {
            db.Boluses.Add(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = other, LegacyId = "elsewhere", DataSource = "elsewhere", Timestamp = now, Insulin = 1 });
            await db.SaveChangesAsync();
        }

        string[] asked = ["by-source", "by-device", "by-span", "by-heart-rate", "by-food", "deleted", "deleted-food", "elsewhere", "nobody"];
        var repository = Repository(tenant);

        (await repository.SourcesWithStatsAsync(asked, CancellationToken.None))
            .Should().BeEquivalentTo("by-source", "by-device", "by-span", "by-heart-rate", "by-food");
        foreach (var source in asked)
        {
            var stats = await repository.StatsBySourceAsync(source, now.AddHours(-24), CancellationToken.None);
            stats.Any(s => s.Count > 0).Should().Be(source.StartsWith("by-", StringComparison.Ordinal), source);
        }

        (await repository.SourcesWithStatsAsync([], CancellationToken.None)).Should().BeEmpty();
    }

    /// <summary>
    /// Rows of <c>boluses</c>, <c>sensor_glucose</c> and <c>state_spans</c> whose handles <paramref name="handles"/> picks, then
    /// an ANALYZE so the planner sizes them from real statistics.
    /// </summary>
    private async Task SeedBulkAsync(Guid tenant, int count, Func<int, (string? DataSource, string Device)> handles)
    {
        var now = DateTime.UtcNow;
        await using (var db = Context(tenant))
        {
            for (var i = 0; i < count; i++)
            {
                var (dataSource, device) = handles(i);
                db.Boluses.Add(new BolusEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = $"bulk-{i}",
                    DataSource = dataSource, Device = device, Timestamp = now.AddMinutes(-i), Insulin = 1,
                });
                db.SensorGlucose.Add(new SensorGlucoseEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = dataSource, Device = device,
                    Timestamp = now.AddMinutes(-i), Mgdl = 100,
                });
                db.StateSpans.Add(new StateSpanEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, Source = dataSource ?? device,
                    Category = "PumpMode", State = "Automatic", StartTimestamp = now.AddMinutes(-i),
                });
            }

            await db.SaveChangesAsync();
        }

        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var analyze = new NpgsqlCommand("ANALYZE boluses, sensor_glucose, state_spans", conn);
        await analyze.ExecuteNonQueryAsync();
    }

    private Task SeedOtherDevicesAsync(Guid tenant, int count) =>
        SeedBulkAsync(tenant, count, i => (i % 2 == 0 ? OtherSource : null, $"phone-{i % 7}"));

    private Task SeedCommonSourceAsync(Guid tenant, int count) =>
        SeedBulkAsync(tenant, count, _ => (Source, Source));

    [Fact]
    public async Task CountsCountEveryLiveRowEitherHandleNamesOnceForTheScopesTenantOnly()
    {
        var tenant = await InsertTenantAsync();
        var other = await InsertTenantAsync();
        var now = DateTime.UtcNow;
        await SeedHandlesAsync(tenant, now);
        await SeedHandlesAsync(other, now.AddDays(-100));

        var counts = await Repository(tenant).CountsBySourceAsync(Source, CancellationToken.None);

        counts.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            [SourceDataTypes.Boluses] = 5,
            [SourceDataTypes.Glucose] = 3,
        });
        (await Repository(tenant).CountsBySourceAsync("nobody", CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheSeededCountedTablesAreReadByTheDeviceIndexForASourceTheTenantHolds()
    {
        var tenant = await InsertTenantAsync();
        await SeedHandlesAsync(tenant, DateTime.UtcNow);
        await SeedOtherDevicesAsync(tenant, 3000);

        await AssertCountedTablePlansAsync(tenant, Source, "nobody");
    }

    [Fact]
    public async Task TheSeededCountedTablesAreReadByTheDeviceIndexForASourceCommonToOtherTenantsAndAbsentFromTheTenant()
    {
        var tenant = await InsertTenantAsync();
        await SeedOtherDevicesAsync(tenant, 3000);
        await SeedCommonSourceAsync(await InsertTenantAsync(), 6000);

        await AssertCountedTablePlansAsync(tenant, Source);
    }

    private async Task AssertCountedTablePlansAsync(Guid tenant, params string[] sources)
    {
        var capture = new QueryCapture();
        var repository = new SourceOwnedDataRepository(
            new SuppliedContextFactory(() => Context(tenant, capture)), User(), Mock.Of<IStatusOverrideKeeper>());

        foreach (var source in sources)
        {
            await repository.SourcesWithStatsAsync([source, "nobody-else"], CancellationToken.None);
            await repository.StatsBySourceAsync(source, DateTime.UtcNow.AddHours(-24), CancellationToken.None);
            await repository.LatestTreatmentTimestampAsync(source, CancellationToken.None);
            await repository.OldestTreatmentTimestampAsync(source, CancellationToken.None);
            await repository.CountsBySourceAsync(source, CancellationToken.None);
        }

        capture.Queries.Should().NotBeEmpty();
        await using var db = Context(tenant);
        await db.Database.OpenConnectionAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        foreach (var (sql, parameters) in capture.Queries)
        {
            await using var explain = new NpgsqlCommand($"EXPLAIN (FORMAT JSON) {sql}", connection);
            explain.Parameters.AddRange(parameters);
            var plan = (string)(await explain.ExecuteScalarAsync())!;

            ScansOf(JsonNode.Parse(plan)![0]!["Plan"]!)
                .Where(scan => (string)scan["Relation Name"]! is "boluses" or "sensor_glucose"
                    || (string)scan["Relation Name"]! is "state_spans" && sql.Contains("unnest("))
                .Should().OnlyContain(scan => BoundBySource(scan),
                    "a read of a table with statistics is a range of an index on its source handles, not of the tenant's rows:\n{0}\n{1}",
                    sql, plan);
        }
    }

    /// <summary>The plan nodes that read a table.</summary>
    private static IEnumerable<JsonNode> ScansOf(JsonNode node) =>
        (node["Relation Name"] is null ? [] : new[] { node })
            .Concat(node["Plans"]?.AsArray().SelectMany(child => ScansOf(child!)) ?? []);

    /// <summary>Whether a scan reads only rows an index condition on the tenant and a source handle bounds.</summary>
    private static bool BoundBySource(JsonNode node) => (string)node["Node Type"]! switch
    {
        "Index Scan" or "Index Only Scan" or "Bitmap Index Scan" =>
            node["Index Cond"]?.GetValue<string>() is { } cond && cond.Contains("tenant_id")
                && (cond.Contains("source") || cond.Contains("device")),
        "BitmapAnd" => node["Plans"]!.AsArray().Any(child => BoundBySource(child!)),
        "BitmapOr" => node["Plans"]!.AsArray().All(child => BoundBySource(child!)),
        "Bitmap Heap Scan" => BoundBySource(node["Plans"]![0]!),
        _ => false,
    };

    /// <summary>
    /// A bolus, a state span, a therapy setting and a status of APS and pump snapshots with its extras,
    /// all under <see cref="Source"/> and written by <paramref name="writer"/>. Returns the status's
    /// correlation id.
    /// </summary>
    private async Task<Guid> SeedWrittenAsync(Guid tenant, Guid? writer)
    {
        var correlationId = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        await using var db = Context(tenant);
        db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = $"bolus-{correlationId:N}",
            DataSource = Source, Timestamp = now, Insulin = 1, WriterGrantId = writer,
        });
        db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, Source = Source,
            Category = "PumpMode", State = "Automatic", StartTimestamp = now, WriterGrantId = writer,
        });
        db.TherapySettings.Add(new TherapySettingsEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, DataSource = Source, Timestamp = now,
            ProfileName = $"Day-{correlationId:N}", WriterGrantId = writer,
        });
        db.DeviceStatusExtras.Add(new DeviceStatusExtrasEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, CorrelationId = correlationId, Timestamp = now,
            ExtrasJson = """{"xdripjs":{"state":6}}""",
        });
        db.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, CorrelationId = correlationId, DataSource = Source,
            AidAlgorithm = "OpenAps", Timestamp = now, WriterGrantId = writer,
        });
        db.PumpSnapshots.Add(new PumpSnapshotEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, CorrelationId = correlationId, DataSource = Source,
            Timestamp = now, WriterGrantId = writer,
        });
        await db.SaveChangesAsync();
        return correlationId;
    }

    [Fact]
    public async Task AWritersPurgeDeletesOnlyTheRowsItsGrantsWroteUnderAHandleAnotherWriterShares()
    {
        var tenant = await InsertTenantAsync();
        Guid writer = Guid.NewGuid(), sharer = Guid.NewGuid();
        var written = await SeedWrittenAsync(tenant, writer);
        var shared = await SeedWrittenAsync(tenant, sharer);
        var unwritten = await SeedWrittenAsync(tenant, writer: null);

        var result = await Repository(tenant).SoftDeleteAsync(RecordSelector.ForWriters([writer]), CancellationToken.None);

        result.DeletedCounts.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            [SourceDataTypes.Boluses] = 1,
            [SourceDataTypes.DeviceStatus] = 2,
            [SourceDataTypes.StateSpans] = 1,
            [SourceDataTypes.Profiles] = 1,
        });
        (await ServedStatusesAsync(tenant)).Should().BeEquivalentTo([shared, unwritten]);
        await using var db = Context(tenant);
        (await db.Boluses.IgnoreQueryFilters().Where(b => b.DeletedAt != null).Select(b => b.WriterGrantId).ToListAsync())
            .Should().Equal(writer);
        (await db.StateSpans.IgnoreQueryFilters().Where(s => s.DeletedAt != null).Select(s => s.WriterGrantId).ToListAsync())
            .Should().Equal(writer);
        (await db.TherapySettings.IgnoreQueryFilters().Where(t => t.DeletedAt != null).Select(t => t.WriterGrantId).ToListAsync())
            .Should().Equal(writer);
        var extras = await db.DeviceStatusExtras.IgnoreQueryFilters().ToDictionaryAsync(e => e.CorrelationId);
        extras[written].DeletedAt.Should().NotBeNull("its writer's purge leaves the status with no live snapshot");
        db.Entry(extras[written]).Property<bool>("DeletedByUser").CurrentValue.Should().BeTrue();
        extras[shared].DeletedAt.Should().BeNull();
        extras[unwritten].DeletedAt.Should().BeNull();
        var bolus = await db.Boluses.IgnoreQueryFilters().SingleAsync(b => b.WriterGrantId == writer);
        db.Entry(bolus).Property<bool>("DeletedByUser").CurrentValue.Should().BeTrue(
            "a user's delete holds the record against a re-upload");
        (await db.MutationAuditLog.Where(a => a.Action == "bulk_delete").Select(a => a.ChangesJson).ToListAsync())
            .Should().NotBeEmpty().And.OnlyContain(json => json!.Contains($"writer_grant_id={writer}"));
    }

    [Fact]
    public async Task AWritersReleaseLiftsOnlyTheTombstonesOfItsGrants()
    {
        var tenant = await InsertTenantAsync();
        Guid writer = Guid.NewGuid(), sharer = Guid.NewGuid();
        var written = await SeedWrittenAsync(tenant, writer);
        var shared = await SeedWrittenAsync(tenant, sharer);
        await Repository(tenant).SoftDeleteAsync(RecordSelector.ForWriters([writer, sharer]), CancellationToken.None);

        await Repository(tenant).AllowReimportAsync(RecordSelector.ForWriters([writer]), CancellationToken.None);

        await using var db = Context(tenant);
        bool HeldAgainstReimport(object entity) => (bool)db.Entry(entity).Property("DeletedByUser").CurrentValue!;
        var boluses = await db.Boluses.IgnoreQueryFilters().ToDictionaryAsync(b => b.WriterGrantId!.Value);
        boluses.Values.Should().OnlyContain(b => b.DeletedAt != null, "the release leaves the rows deleted");
        HeldAgainstReimport(boluses[writer]).Should().BeFalse();
        HeldAgainstReimport(boluses[sharer]).Should().BeTrue("another writer's tombstone under the same handle stays");
        var extras = await db.DeviceStatusExtras.IgnoreQueryFilters().ToDictionaryAsync(e => e.CorrelationId);
        HeldAgainstReimport(extras[written]).Should().BeFalse();
        HeldAgainstReimport(extras[shared]).Should().BeTrue();
    }

    private async Task<Guid> SeedAloneAsync(
        Guid tenant, string? source = null, string? device = null, Guid? writer = null, bool withLiveSnapshot = false, bool ownSnapshot = false)
    {
        var correlationId = Guid.CreateVersion7();
        await using var db = Context(tenant);
        db.DeviceStatusExtras.Add(new DeviceStatusExtrasEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            CorrelationId = correlationId,
            Timestamp = DateTime.UtcNow,
            DataSource = source,
            Device = device,
            WriterGrantId = writer,
            ExtrasJson = """{"meter":{"batteryLevel":40}}""",
        });
        if (withLiveSnapshot)
        {
            db.PumpSnapshots.Add(new PumpSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                CorrelationId = correlationId,
                DataSource = ownSnapshot ? source : OtherSource,
                WriterGrantId = ownSnapshot ? writer : null,
                Timestamp = DateTime.UtcNow,
            });
        }

        await db.SaveChangesAsync();
        return correlationId;
    }

    /// <summary>
    /// The rows that <paramref name="byWriter"/> or <see cref="Source"/> names of statuses without a snapshot, and rows
    /// it must leave: another's, one that names nobody, and the extras beside another source's live snapshot.
    /// </summary>
    private async Task<(Guid[] Named, Guid[] Kept)> SeedAloneAndOthersAsync(Guid tenant, Guid? byWriter)
    {
        var other = Guid.NewGuid();
        Guid[] named = byWriter is { } writer
            ? [await SeedAloneAsync(tenant, writer: writer)]
            : [await SeedAloneAsync(tenant, Source), await SeedAloneAsync(tenant, device: Source), await SeedAloneAsync(tenant, OtherSource, Source)];
        return (named,
        [
            await SeedAloneAsync(tenant, OtherSource, OtherSource, other),
            await SeedAloneAsync(tenant),
            await SeedAloneAsync(tenant, Source, Source, byWriter, withLiveSnapshot: true),
        ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APurgeDeletesAndCountsTheStatusesWithoutASnapshot_AndTheReleaseFreesThem(bool byWriter)
    {
        var tenant = await InsertTenantAsync();
        Guid? writer = byWriter ? Guid.NewGuid() : null;
        var (named, kept) = await SeedAloneAndOthersAsync(tenant, writer);
        var withSnapshot = await SeedAloneAsync(tenant, Source, writer: writer, withLiveSnapshot: true, ownSnapshot: true);
        var selector = byWriter ? RecordSelector.ForWriters([writer!.Value]) : RecordSelector.ForSource(Source);
        var preview = await Repository(tenant).CountsBySourceAsync(Source, CancellationToken.None);

        var result = await Repository(tenant).SoftDeleteAsync(selector, CancellationToken.None);

        result.DeletedCounts[SourceDataTypes.DeviceStatus].Should().Be(named.Length + 1, "the extras beside a snapshot are no status of their own");
        if (!byWriter)
            preview[SourceDataTypes.DeviceStatus].Should().Be(named.Length + 1);
        (await ServedStatusesAsync(tenant)).Should().BeEquivalentTo(kept);
        (await HeldExtrasAsync(tenant)).Should().BeEquivalentTo([.. named, withSnapshot], "a person's delete holds them against a re-upload");

        await Repository(tenant).AllowReimportAsync(selector, CancellationToken.None);

        (await HeldExtrasAsync(tenant)).Should().BeEmpty();
        (await ServedStatusesAsync(tenant)).Should().BeEquivalentTo(kept);
    }

    [Fact]
    public async Task ASourceWithOnlyStatusesWithoutASnapshotIsFoundAndDescribed()
    {
        var tenant = await InsertTenantAsync();
        var writer = Guid.NewGuid();
        await SeedAloneAsync(tenant, Source, writer: writer);
        await SeedAloneAsync(tenant, Source, writer: writer);
        await SeedAloneAsync(tenant, device: "rig://alone");
        await SeedAloneAsync(tenant, "beside", withLiveSnapshot: true);
        var repository = Repository(tenant);
        var (window, day) = (DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(-1));

        (await repository.HoldsRowsAsync(Source, default)).Should().BeTrue();
        (await repository.HoldsRowsAsync("rig://alone", default)).Should().BeTrue();
        (await repository.HoldsRowsByDataSourceAsync(Source, default)).Should().BeTrue();
        (await repository.HoldsRowsAsync("beside", default)).Should().BeFalse("its only row is a part of another source's status");
        (await repository.SourcesWithStatsAsync([Source, "rig://alone", "beside"], default)).Should().BeEquivalentTo([Source, "rig://alone"]);
        var stats = (await repository.StatsBySourceAsync(Source, day, default)).Single(s => s.DataType == SourceDataTypes.DeviceStatus);
        (stats.Count, stats.CountLast24Hours).Should().Be((2, 2));
        stats.Latest.Should().NotBeNull();
        (await repository.BucketsAsync(window, day, default)).Where(b => b.DataType == SourceDataTypes.DeviceStatus)
            .Select(b => (b.Key, b.Count)).Should().BeEquivalentTo([(Source, 2L), ("rig://alone", 1L)]);
        (await repository.WriterBucketsAsync(window, day, shownOnly: false, default)).Where(b => b.WriterGrantId == writer)
            .Select(b => (b.DataType, b.Count)).Should().Equal((SourceDataTypes.DeviceStatus, 2L));
    }

    [Fact]
    public async Task TheDeleteOfAStatusWithoutASnapshotMovesTheNewestStampOfTheDeviceStatuses()
    {
        var tenant = await InsertTenantAsync();
        async Task<DateTime?> NewestAsync()
        {
            await using var db = Context(tenant);
            var stamps = new List<DateTime?>();
            foreach (var read in V4RecordTables.LastModified["devicestatus"])
                stamps.Add(await read(db, default));
            return stamps.Max();
        }

        (await NewestAsync()).Should().BeNull();
        await SeedAloneAsync(tenant, Source);
        var stored = await NewestAsync();
        stored.Should().NotBeNull();

        await Repository(tenant).SoftDeleteAsync(RecordSelector.ForSource(Source), default);

        (await NewestAsync()).Should().BeAfter(stored!.Value);
    }

    private async Task<List<Guid>> HeldExtrasAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.DeviceStatusExtras.IgnoreQueryFilters().Where(e => EF.Property<bool>(e, "DeletedByUser"))
            .Select(e => e.CorrelationId).ToListAsync();
    }

    [Fact]
    public async Task ContestedOverrideLookupSkipsSnapshotScansWhenNoOtherSourceExistsAndBoundsThemBySourceWhenOneDoes()
    {
        const string device = "openaps://rig";
        var tenant = await InsertTenantAsync();
        var start = DateTimeOffset
            .FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds()).UtcDateTime;
        var spanIds = new List<Guid>();

        await using (var seed = Context(tenant))
        {
            for (var i = 0; i < 12; i++)
            {
                var key = $"override-{i}";
                var at = start.AddHours(i * 2);
                var spanId = Guid.CreateVersion7();
                spanIds.Add(spanId);
                seed.ApsSnapshots.Add(new ApsSnapshotEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = key,
                    DataSource = Source, Device = device, AidAlgorithm = "OpenAps", Timestamp = at,
                });
                seed.StateSpans.Add(new StateSpanEntity
                {
                    Id = spanId, TenantId = tenant, LegacyId = key, Source = device,
                    Category = nameof(StateSpanCategory.Override), State = "Custom",
                    StartTimestamp = at, EndTimestamp = at.AddHours(1),
                });
            }

            seed.ApsSnapshots.AddRange(Enumerable.Range(0, 1500).Select(i => new ApsSnapshotEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = $"bulk-aps-{i}",
                DataSource = Source, Device = device, AidAlgorithm = "OpenAps", Timestamp = start.AddMinutes(i),
            }));
            seed.PumpSnapshots.AddRange(Enumerable.Range(0, 100).Select(i => new PumpSnapshotEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = $"bulk-pump-{i}",
                DataSource = Source, Device = device, Timestamp = start.AddMinutes(i),
            }));
            seed.UploaderSnapshots.AddRange(Enumerable.Range(0, 100).Select(i => new UploaderSnapshotEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = $"bulk-uploader-{i}",
                DataSource = Source, Device = device, Timestamp = start.AddMinutes(i),
            }));
            await seed.SaveChangesAsync();
        }

        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await using var analyze = new NpgsqlCommand(
                "ANALYZE aps_snapshots, pump_snapshots, uploader_snapshots, state_spans", conn);
            await analyze.ExecuteNonQueryAsync();
        }

        OpenedStatusOverrides? captured = null;
        var keeper = new Mock<IStatusOverrideKeeper>();
        keeper.Setup(k => k.CountUnheldAsync(
                It.IsAny<OpenedStatusOverrides>(), It.IsAny<RecordSelector>(), It.IsAny<CancellationToken>()))
            .Callback<OpenedStatusOverrides, RecordSelector, CancellationToken>((opened, _, _) => captured = opened)
            .ReturnsAsync(0);

        var singleCapture = new QueryCapture();
        var singleRepo = new SourceOwnedDataRepository(
            new SuppliedContextFactory(() => Context(tenant, singleCapture)), User(), keeper.Object);

        await singleRepo.CountsBySourceAsync(Source, CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.Spans.Should().HaveCount(12).And.OnlyContain(s => !s.Contested);
        singleCapture.Queries.Should().NotContain(q =>
            q.Sql.Contains("state_spans")
            && (q.Sql.Contains("aps_snapshots") || q.Sql.Contains("pump_snapshots") || q.Sql.Contains("uploader_snapshots")));

        await using (var seed = Context(tenant))
        {
            seed.ApsSnapshots.Add(new ApsSnapshotEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = "other-non-null",
                DataSource = OtherSource, Device = device, AidAlgorithm = "OpenAps",
                Timestamp = start.AddMinutes(30),
            });
            seed.ApsSnapshots.Add(new ApsSnapshotEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = "other-null",
                DataSource = null, Device = device, AidAlgorithm = "OpenAps",
                Timestamp = start.AddHours(2).AddMinutes(30),
            });
            await seed.SaveChangesAsync();
        }

        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await using var analyze = new NpgsqlCommand("ANALYZE aps_snapshots", conn);
            await analyze.ExecuteNonQueryAsync();
        }

        captured = null;
        var multiCapture = new QueryCapture();
        var multiRepo = new SourceOwnedDataRepository(
            new SuppliedContextFactory(() => Context(tenant, multiCapture)), User(), keeper.Object);

        await multiRepo.CountsBySourceAsync(Source, CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.Spans.Should().HaveCount(12);
        captured.Spans.Where(s => s.Contested).Select(s => s.Id)
            .Should().BeEquivalentTo([spanIds[0], spanIds[1]]);

        var correlated = multiCapture.Queries
            .Where(q => q.Sql.Contains("state_spans") && q.Sql.Contains("aps_snapshots"))
            .ToList();
        correlated.Should().NotBeEmpty();

        await using var explainDb = Context(tenant);
        await explainDb.Database.OpenConnectionAsync();
        await using var transaction = await explainDb.Database.BeginTransactionAsync();
        var connection = (NpgsqlConnection)explainDb.Database.GetDbConnection();
        foreach (var (sql, parameters) in correlated)
        {
            await using var explain = new NpgsqlCommand($"EXPLAIN (FORMAT JSON) {sql}", connection);
            explain.Parameters.AddRange(parameters);
            var plan = (string)(await explain.ExecuteScalarAsync())!;

            var apsScans = ScansOf(JsonNode.Parse(plan)![0]!["Plan"]!)
                .Where(scan => (string)scan["Relation Name"]! == "aps_snapshots")
                .ToList();
            apsScans.Should().Contain(scan => BoundBySource(scan),
                "the range subquery must use an index bounded on tenant_id and data_source:\n{0}\n{1}",
                sql, plan);
            apsScans.Should().OnlyContain(scan => BoundBySource(scan) || IsPointTimestampScan(scan),
                "contested override lookup must not range-scan excluded sources:\n{0}\n{1}",
                sql, plan);
        }
    }

    private static bool IsPointTimestampScan(JsonNode node) =>
        (string)node["Node Type"]! is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan"
        && node["Index Cond"]?.GetValue<string>() is { } cond
        && cond.Contains("tenant_id")
        && cond.Contains("\"timestamp\" =");

    private static TestAuditActor User() => new() { SubjectName = "tester" };
}
