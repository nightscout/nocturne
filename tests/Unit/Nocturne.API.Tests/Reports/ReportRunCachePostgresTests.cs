using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// The readings the run cache takes from a wider read, on PostgreSQL under the runtime role and Row Level Security,
/// are the rows the repository returns for the range alone: its inclusive bounds, its order, the other stream and the
/// duplicate copies it hides, the other tenant it cannot see, and the history clamp and share categories of the reader.
/// </summary>
[Trait("Category", "Integration")]
public class ReportRunCachePostgresTests(ReportRunCachePostgresTests.Database database)
    : IClassFixture<ReportRunCachePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("report_run_cache")
    {
        public Guid Tenant { get; private set; }

        /// <summary>
        /// The instant the readings are seeded back from. The history clamp is the database's <c>now()</c>, so it is
        /// the clock's time, to the second so the readings sit on whole five minutes from it.
        /// </summary>
        public DateTimeOffset Now { get; private set; }

        public DbContextOptions<NocturneDbContext> Options => TestContexts.Options(AppConnectionString);

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            var clock = DateTimeOffset.UtcNow;
            Now = new DateTimeOffset(clock.Ticks - clock.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
            Tenant = await SeedAsync();
            await SeedAsync();
        }

        private const string SecondaryStream = "b";
        private const string DuplicateCopy = "a-copy";

        /// <summary>
        /// A tenant with a reading every five minutes over four days, a second reading at every whole hour, and at every
        /// whole hour a copy on another stream and a duplicate copy, which a canonical read hides. Saves leave both flags
        /// to their writers, so they are set after the insert.
        /// </summary>
        private async Task<Guid> SeedAsync()
        {
            var tenant = Guid.NewGuid();
            await using (var conn = new NpgsqlConnection(MigratorConnectionString))
            {
                await conn.OpenAsync();
                await conn.SeedTenantAsync(tenant, $"report-run-cache-{tenant:N}", "report-run-cache");
            }

            await using var db = new NocturneDbContext(Options) { TenantId = tenant };
            for (var i = 0; i <= 4 * 288; i++)
            {
                var at = Now.AddMinutes(-5.0 * i).UtcDateTime;
                db.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = at, Mgdl = 40 + i * 37 % 330, DataSource = "a" });
                if (i % 12 != 0)
                    continue;
                db.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = at, Mgdl = 77, DataSource = "a" });
                db.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = at, Mgdl = 300, DataSource = SecondaryStream });
                db.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.CreateVersion7(), Timestamp = at, Mgdl = 301, DataSource = DuplicateCopy });
            }
            await db.SaveChangesAsync();
            await db.SensorGlucose.Where(e => e.DataSource == SecondaryStream)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsSecondaryStream, true));
            await db.SensorGlucose.Where(e => e.DataSource == DuplicateCopy)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsDuplicate, true));
            return tenant;
        }
    }

    /// <summary>Ranges inside the last three days, by hours before <see cref="Database.Now"/>.</summary>
    public static TheoryData<string, double, double> Inside => new()
    {
        { "from the read's start", 72, 48 },
        { "to the read's end", 24, 0 },
        { "edges on whole hours", 36, 30 },
        { "edges between readings", 47.96, 12.04 },
        { "the last twenty hours", 20, 2 },
    };

    /// <summary>The readings the cache returns for <paramref name="from"/> to <paramref name="to"/> as <paramref name="reader"/>.</summary>
    private sealed class Reader(Database database, ICategoryReadContext? reader) : IAsyncDisposable
    {
        private readonly NocturneDbContext _seed = new NocturneDbContext(database.Options) { TenantId = database.Tenant }.ReadingFrom(reader: reader);
        private ServiceProvider? _services;

        public ReportReadLog Log { get; } = new();

        public ReportRunCache Cache { get; } = new();

        private IServiceProvider Services => _services ??= new ServiceCollection()
            .AddSingleton<ISensorGlucoseRepository>(new SensorGlucoseRepository(
                _seed.AsFactory(), Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System))
            .BuildServiceProvider();

        public async Task<IReadOnlyList<SensorGlucose>> ReadAsync(DateTimeOffset from, DateTimeOffset to, bool shared = true) =>
            await (shared ? Cache : new ReportRunCache()).GlucoseAsync(
                new ReportDatasetRequest(new GlucoseStatisticsParameters(), ReportPanelKind.StatTiles, from, to, false,
                    new HashSet<string>([Scope.GlucoseRead]), Services, Log, HistoryClamped: reader?.IsHistoryClamped == true,
                    RunCache: shared ? Cache : null),
                CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            if (_services is not null)
                await _services.DisposeAsync();
            await _seed.DisposeAsync();
        }
    }

    private static IEnumerable<(Guid, DateTime)> Keys(IEnumerable<SensorGlucose> rows) => rows.Select(r => (r.Id, r.Timestamp));

    private static CategoryReadContext Clamped()
    {
        var reader = new CategoryReadContext();
        reader.ClampMemberHistory();
        return reader;
    }

    private static CategoryReadContext Share(string categories)
    {
        var reader = new CategoryReadContext();
        reader.MarkShare();
        reader.SetVisibleCategories(categories);
        reader.SetFullHistory(true);
        return reader;
    }

    [Theory]
    [MemberData(nameof(Inside))]
    public async Task A_range_taken_from_a_wider_read_is_the_rows_the_repository_returns_for_it(string range, double fromHours, double toHours)
    {
        await using var owner = new Reader(database, null);
        var now = database.Now;
        var wide = await owner.ReadAsync(now.AddDays(-3), now);
        var counted = owner.Log.RecordCount;

        var slice = await owner.ReadAsync(now.AddHours(-fromHours), now.AddHours(-toHours));
        var alone = await owner.ReadAsync(now.AddHours(-fromHours), now.AddHours(-toHours), shared: false);

        Keys(slice).Should().Equal(Keys(alone), $"{range} holds the rows its own read returns, in its order");
        slice.Should().NotBeEmpty();
        wide.Should().HaveCount(3 * 288 + 1 + 3 * 24 + 1, "one tenant's canonical readings, each copy once, both ends included");
        owner.Log.RecordCount.Should().Be(counted + alone.Count, "the range taken from the read is not counted again");
    }

    [Fact]
    public async Task A_range_whose_bounds_fall_between_microseconds_is_the_rows_the_repository_returns_for_it()
    {
        await using var owner = new Reader(database, null);
        var now = database.Now;
        await owner.ReadAsync(now.AddDays(-3), now);
        var from = now.AddHours(-36).AddTicks(5);
        var to = now.AddHours(-30).AddTicks(3);

        var slice = await owner.ReadAsync(from, to);
        var alone = await owner.ReadAsync(from, to, shared: false);

        Keys(slice).Should().Equal(Keys(alone), "the database compares the bounds to the microsecond, and so does the slice");
        slice.Should().Contain(r => r.Timestamp == now.AddHours(-36).UtcDateTime, "the reading five ticks before the start is in its microsecond");
        slice.Should().Contain(r => r.Timestamp == now.AddHours(-30).UtcDateTime);
    }

    [Theory]
    [MemberData(nameof(Inside))]
    public async Task A_history_clamped_reader_takes_from_a_wider_read_only_what_it_reads_of_the_range_alone(
        string range, double fromHours, double toHours)
    {
        await using var clamped = new Reader(database, Clamped());
        var now = database.Now;
        var wide = await clamped.ReadAsync(now.AddDays(-3), now);

        var slice = await clamped.ReadAsync(now.AddHours(-fromHours), now.AddHours(-toHours));
        var alone = await clamped.ReadAsync(now.AddHours(-fromHours), now.AddHours(-toHours), shared: false);

        wide.Should().NotBeEmpty().And.OnlyContain(r => r.Timestamp >= now.AddHours(-24).UtcDateTime, "the wider read is clamped as any read is");
        Keys(slice).Should().Equal(Keys(alone), $"{range} holds what the clamped reader reads of it alone");
    }

    [Fact]
    public async Task A_share_reads_through_a_wider_read_only_the_categories_it_was_given()
    {
        await using var owner = new Reader(database, null);
        await using var withGlucose = new Reader(database, Share(Scope.GlucoseRead));
        await using var withoutGlucose = new Reader(database, Share(Scope.TreatmentsRead));
        var now = database.Now;

        await withGlucose.ReadAsync(now.AddDays(-3), now);
        await withoutGlucose.ReadAsync(now.AddDays(-3), now);

        Keys(await withGlucose.ReadAsync(now.AddHours(-36), now.AddHours(-30)))
            .Should().Equal(Keys(await owner.ReadAsync(now.AddHours(-36), now.AddHours(-30))));
        (await withoutGlucose.ReadAsync(now.AddHours(-36), now.AddHours(-30))).Should().BeEmpty();
        withoutGlucose.Log.Datasets.Should().BeEmpty("a share without glucose read no readings");
    }
}
