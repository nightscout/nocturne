using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The one-time split of stored groups that hide a second dose of one app
/// (<see cref="DuplicateReconciler.SplitHiddenDosesAsync"/>), against PostgreSQL under the runtime role
/// and Row Level Security.
/// </summary>
[Trait("Category", "Integration")]
public class HiddenDoseSplitTests(HiddenDoseSplitTests.Database database) : IClassFixture<HiddenDoseSplitTests.Database>
{
    public sealed class Database() : MigratedDatabase("hidden_dose_split");

    private readonly DateTime _at = Truncated(DateTime.UtcNow.AddDays(-30));

    [Fact]
    public async Task Two_doses_one_app_sent_20_seconds_apart_read_back_as_two_and_a_second_run_changes_nothing()
    {
        var tenant = await SeedTenantAsync();
        var first = Bolus(tenant, _at);
        var second = Bolus(tenant, _at.AddSeconds(20));
        await LinkedAsync(tenant, RecordType.Bolus, first, second);
        (await ShownAsync(tenant)).Should().Equal(first.Id);
        var stamps = await StampsAsync(tenant);
        var log = new List<string>();
        var changes = new List<Type>();

        await SplitAsync(tenant, log, changes);

        (await ShownAsync(tenant)).Should().Equal(first.Id, second.Id);
        changes.Should().Equal(typeof(Nocturne.Core.Models.V4.Bolus));
        log.Should().ContainSingle().Which.Should().StartWith($"Split 1 Bolus duplicate groups of tenant {tenant} into 1 more; left 0 ");
        (await StampsAsync(tenant)).Should().Equal(stamps, "no client is sent an old dose as new");

        var links = await LinksAsync(tenant);
        await SplitAsync(tenant, log, changes);

        (await LinksAsync(tenant)).Should().BeEquivalentTo(links);
        log.Should().ContainSingle("a second run has nothing to tell");
        changes.Should().ContainSingle();
    }

    /// <summary>
    /// The old linking put both direct doses into the group of the connector's first copy, and left its
    /// second copy alone. The reconcile cursor has passed all of them.
    /// </summary>
    [Fact]
    public async Task Two_doses_that_two_sources_reported_read_back_as_two_after_the_next_reconcile()
    {
        var tenant = await SeedTenantAsync();
        var relayed = Bolus(tenant, _at.AddSeconds(1), DataSources.GlookoConnector, device: null);
        var relayedAgain = Bolus(tenant, _at.AddSeconds(21), DataSources.GlookoConnector, device: null);
        var first = Bolus(tenant, _at);
        var second = Bolus(tenant, _at.AddSeconds(20));
        await LinkedAsync(tenant, RecordType.Bolus, relayed, first, second);
        await LinkedAsync(tenant, RecordType.Bolus, relayedAgain);
        await ReconcileAsync(tenant);
        (await ShownAsync(tenant)).Should().Equal(relayed.Id, relayedAgain.Id);

        await SplitAsync(tenant);

        (await ShownAsync(tenant)).Should().Equal([relayed.Id, second.Id, relayedAgain.Id], "until the reconcile has run");
        await AgeLinksAsync(tenant, "10 minutes", since: "30 minutes");
        await ReconcileAsync(tenant);
        (await ShownAsync(tenant)).Should().HaveCount(2).And.Contain(relayed.Id);
        (await LinksAsync(tenant)).Select(l => l.CanonicalId).Distinct().Should().HaveCount(2);

        await SplitAsync(tenant);
        (await ShownAsync(tenant)).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_new_group_is_stamped_past_a_cursor_that_is_ahead_of_the_clock()
    {
        var tenant = await SeedTenantAsync();
        await LinkedAsync(tenant, RecordType.Bolus, Bolus(tenant, _at), Bolus(tenant, _at.AddSeconds(20)));
        var ahead = Truncated(DateTime.UtcNow.AddHours(1));
        await using (var ctx = Context(tenant))
            await DuplicateReconciler.SetCursorAsync(ctx, new ReconcileCursor(ahead, Guid.CreateVersion7()), default);

        await SplitAsync(tenant);

        (await LinksAsync(tenant)).Where(l => l.SysCreatedAt > ahead).Should().ContainSingle();
    }

    [Fact]
    public async Task A_full_deduplication_run_does_not_join_the_two_doses_again()
    {
        var tenant = await SeedTenantAsync();
        var first = Bolus(tenant, _at);
        var second = Bolus(tenant, _at.AddSeconds(20));
        await LinkedAsync(tenant, RecordType.Bolus, first, second);

        await SplitAsync(tenant);
        await using (var ctx = Context(tenant))
            await DeduplicationModules.Admin(ctx.AsFactory(), tenant).RunFullAsync();

        (await ShownAsync(tenant)).Should().Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task Doses_less_than_a_second_apart_and_a_connectors_doses_stay_one()
    {
        var tenant = await SeedTenantAsync();
        var copied = Bolus(tenant, _at);
        await LinkedAsync(tenant, RecordType.Bolus, copied, Bolus(tenant, _at.AddMilliseconds(999)));
        var pulled = Bolus(tenant, _at.AddHours(1), DataSources.NightscoutConnector);
        await LinkedAsync(tenant, RecordType.Bolus, pulled, Bolus(tenant, _at.AddHours(1).AddSeconds(20), DataSources.NightscoutConnector));
        var log = new List<string>();

        await SplitAsync(tenant, log);

        (await ShownAsync(tenant)).Should().Equal(copied.Id, pulled.Id);
        log.Should().BeEmpty();
    }

    [Fact]
    public async Task Doses_that_name_no_app_stay_one_and_the_log_counts_them()
    {
        var tenant = await SeedTenantAsync();
        var first = Bolus(tenant, _at, device: "Mom");
        await LinkedAsync(tenant, RecordType.Bolus, first, Bolus(tenant, _at.AddSeconds(20), device: "Mom"));
        var log = new List<string>();
        var changes = new List<Type>();

        await SplitAsync(tenant, log, changes);

        (await ShownAsync(tenant)).Should().Equal(first.Id);
        log.Should().ContainSingle().Which.Should().StartWith("Split 0 Bolus").And.Contain("left 1 that may hide a dose whose copy names no app, and 0 ");
        changes.Should().BeEmpty();
    }

    /// <summary>Tidepool sends one meal as two records, and a deleted record and the same one written again are one.</summary>
    [Fact]
    public async Task Tidepool_carb_pairs_and_a_deleted_record_with_its_new_copy_stay_one()
    {
        var tenant = await SeedTenantAsync();
        await LinkedAsync(tenant, RecordType.CarbIntake,
            Carbs(tenant, _at, DataSources.TidepoolConnector), Carbs(tenant, _at.AddSeconds(5), DataSources.TidepoolConnector));
        var written = Carbs(tenant, _at.AddHours(1), DataSources.Trio);
        var deleted = Carbs(tenant, _at.AddHours(1).AddSeconds(5), DataSources.Trio);
        (written.SyncIdentifier, deleted.SyncIdentifier, deleted.DeletedAt) = ("meal", "meal", _at.AddHours(2));
        await LinkedAsync(tenant, RecordType.CarbIntake, written, deleted);
        var links = await LinksAsync(tenant);

        await SplitAsync(tenant);

        (await LinksAsync(tenant)).Should().BeEquivalentTo(links);
    }

    [Fact]
    public async Task Another_tenants_groups_are_not_split()
    {
        var tenant = await SeedTenantAsync();
        var other = await SeedTenantAsync();
        await LinkedAsync(other, RecordType.Bolus, Bolus(other, _at), Bolus(other, _at.AddSeconds(20)));

        await SplitAsync(tenant);

        (await ShownAsync(other)).Should().ContainSingle();
    }

    /// <summary>A connector's copy of the second dose goes with it, and does not lead it.</summary>
    [Fact]
    public async Task The_new_group_is_led_by_the_devices_own_record_over_a_relays()
    {
        var tenant = await SeedTenantAsync();
        var first = Bolus(tenant, _at);
        var second = Bolus(tenant, _at.AddSeconds(20));
        var relayed = Bolus(tenant, _at.AddSeconds(19), DataSources.GlookoConnector, device: null);
        await LinkedAsync(tenant, RecordType.Bolus, first, relayed, second);

        await SplitAsync(tenant);

        (await ShownAsync(tenant)).Should().Equal(first.Id, second.Id);
        var links = await LinksAsync(tenant);
        links.Single(l => l.RecordId == relayed.Id).CanonicalId
            .Should().Be(links.Single(l => l.RecordId == second.Id).CanonicalId);
    }

    /// <summary>More groups than one batch holds, in one slice and in slices that each stop after a batch.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_group_is_split_however_often_the_walk_stops(bool stopsAfterEachBatch)
    {
        const int groups = HiddenDoseSplit.PageSize + 1;
        var tenant = await SeedTenantAsync();
        await using (var seed = Context(tenant))
        {
            var copies = new List<Guid>();
            for (var i = 0; i < groups; i++)
            {
                var canonical = Guid.CreateVersion7();
                var first = Bolus(tenant, _at.AddMinutes(-i));
                var second = Bolus(tenant, _at.AddMinutes(-i).AddSeconds(20));
                seed.Boluses.AddRange(first, second);
                seed.LinkedRecords.AddRange(Link(canonical, first, true), Link(canonical, second, false));
                copies.Add(second.Id);
            }

            await DuplicateGroups.FlagAsync(seed, RecordType.Bolus, [.. copies]);
        }

        await LinkedAsync(tenant, RecordType.CarbIntake, Carbs(tenant, _at, DataSources.Trio), Carbs(tenant, _at.AddSeconds(20), DataSources.Trio));

        await SplitAsync(tenant, sliceLength: stopsAfterEachBatch ? TimeSpan.Zero : null);

        (await ShownAsync(tenant)).Should().HaveCount(2 * groups);
        await using var check = Context(tenant);
        (await check.CarbIntakes.AsNoTracking().CountAsync(c => !c.IsDuplicate)).Should().Be(2);
    }

    /// <summary>
    /// The connector's clock is ahead or behind, so its copy in the group is nearer to the other dose, and its
    /// other copy, linked or pruned to no link, already shows the hidden dose.
    /// </summary>
    [Theory]
    [InlineData(15, 35, false, null)]
    [InlineData(15, 35, true, null)]
    [InlineData(5, -15, false, null)]
    [InlineData(300, 320, false, null)]
    [InlineData(15, 35, false, 18)]
    [InlineData(15, 35, false, 1)]
    public async Task Two_doses_a_drifted_source_reported_too_never_read_back_as_three(int inside, int outside, bool pruned, int? deletedAt)
    {
        var tenant = await SeedTenantAsync();
        List<BolusEntity> group =
        [
            Bolus(tenant, _at, DataSources.Trio),
            Bolus(tenant, _at.AddSeconds(inside), DataSources.GlookoConnector, device: null),
            Bolus(tenant, _at.AddSeconds(20), DataSources.Trio),
        ];
        if (deletedAt is { } seconds)
        {
            group.Add(Bolus(tenant, _at.AddSeconds(seconds), DataSources.GlookoConnector, device: null));
            group[^1].DeletedAt = _at.AddHours(1);
        }

        await LinkedAsync(tenant, RecordType.Bolus, [.. group]);
        var other = Bolus(tenant, _at.AddSeconds(outside), DataSources.GlookoConnector, device: null);
        await LinkedAsync(tenant, RecordType.Bolus, other);
        await ReconcileAsync(tenant);
        if (pruned)
        {
            await using var ctx = Context(tenant);
            await ctx.LinkedRecords.Where(l => l.RecordId == other.Id).ExecuteDeleteAsync();
            await ctx.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.SysCreatedAt, b => b.SysCreatedAt.AddDays(-2)));
        }

        (await ShownAsync(tenant)).Should().HaveCount(2);

        await SplitAsync(tenant);
        await using (var ctx = Context(tenant))
            await ctx.LinkedRecords.Where(l => l.SysCreatedAt > DateTime.UtcNow.AddMinutes(-30))
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.SysCreatedAt, l => l.SysCreatedAt.AddMinutes(-10)));
        await ReconcileAsync(tenant);

        (await ShownAsync(tenant)).Should().HaveCount(2);
    }

    /// <summary>
    /// Tidepool holds the second dose twice, and one copy is deleted. A copy that a person restored joins no other
    /// group, so it already shows the hidden dose.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_doses_that_Tidepool_reported_too_never_read_back_as_three(bool restored)
    {
        var tenant = await SeedTenantAsync();
        await LinkedAsync(
            tenant, RecordType.Bolus,
            Bolus(tenant, _at, DataSources.Trio),
            Bolus(tenant, _at.AddSeconds(5), DataSources.TidepoolConnector, device: null),
            Bolus(tenant, _at.AddSeconds(20), DataSources.Trio));
        var outside = Bolus(tenant, _at.AddSeconds(25), DataSources.TidepoolConnector, device: null);
        await LinkedAsync(tenant, RecordType.Bolus, outside);
        var deleted = Bolus(tenant, _at.AddSeconds(25), DataSources.TidepoolConnector, device: null);
        deleted.DeletedAt = _at.AddHours(1);
        await LinkedAsync(tenant, RecordType.Bolus, deleted);
        await using (var ctx = Context(tenant))
        {
            if (restored)
                ctx.MutationAuditLog.Add(new MutationAuditLogEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, EntityType = "Bolus", EntityId = outside.Id,
                    Action = "restore", CreatedAt = _at.AddHours(2),
                });
            await ctx.SaveChangesAsync();
        }

        await ReconcileAsync(tenant);
        await SplitAsync(tenant);

        (await ShownAsync(tenant)).Should().HaveCount(restored ? 2 : 3, "only a copy that will join a dose may be split from");

        await using (var ctx = Context(tenant))
            await ctx.LinkedRecords.Where(l => l.SysCreatedAt > DateTime.UtcNow.AddMinutes(-30))
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.SysCreatedAt, l => l.SysCreatedAt.AddMinutes(-10)));
        await ReconcileAsync(tenant);

        (await ShownAsync(tenant)).Should().HaveCount(2);
    }

    /// <summary>A dead primary hides both doses; the split leads each with a live one.</summary>
    [Fact]
    public async Task Two_doses_behind_a_deleted_primary_are_both_shown()
    {
        var tenant = await SeedTenantAsync();
        var deleted = Bolus(tenant, _at.AddSeconds(-5), DataSources.GlookoConnector, device: null);
        deleted.DeletedAt = _at.AddHours(1);
        var first = Bolus(tenant, _at);
        var second = Bolus(tenant, _at.AddSeconds(20));
        await LinkedAsync(tenant, RecordType.Bolus, deleted, first, second);

        await SplitAsync(tenant);

        (await ShownAsync(tenant)).Should().Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task A_dose_that_now_holds_another_amount_keeps_its_group_whole()
    {
        var tenant = await SeedTenantAsync();
        var first = Bolus(tenant, _at);
        await LinkedAsync(tenant, RecordType.Bolus, first, Bolus(tenant, _at.AddSeconds(20)));
        await using (var ctx = Context(tenant))
            await ctx.Boluses.Where(b => b.Id == first.Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.Insulin, 4.0));

        await SplitAsync(tenant);

        (await ShownAsync(tenant)).Should().Equal(first.Id);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("pump-7", 1)]
    public async Task A_records_pump_event_and_time_are_read_as_they_are_now(string? pumpRecordId, int doses)
    {
        var tenant = await SeedTenantAsync();
        BolusEntity[] boluses = [Bolus(tenant, _at), Bolus(tenant, _at.AddSeconds(20))];
        TempBasalEntity[] tempBasals = [TempBasal(tenant, _at), TempBasal(tenant, _at.AddSeconds(20))];
        foreach (var bolus in boluses)
            bolus.PumpRecordId = pumpRecordId;
        foreach (var tempBasal in tempBasals)
            tempBasal.PumpRecordId = pumpRecordId;
        await LinkedAsync(tenant, RecordType.Bolus, boluses);
        await using (var seed = Context(tenant))
        {
            seed.TempBasals.AddRange(tempBasals);
            await DuplicateGroups.LinkAsync(seed, RecordType.TempBasal, tempBasals[0].Id, tempBasals[1].Id);
            await seed.LinkedRecords.Where(l => l.RecordId == tempBasals[1].Id)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.SourceTimestamp, l => l.SourceTimestamp + 20_000));
        }

        await SplitAsync(tenant);

        (await ShownAsync(tenant)).Should().HaveCount(doses);
        await using var check = Context(tenant);
        (await check.TempBasals.AsNoTracking().CountAsync(t => !t.IsDuplicate)).Should().Be(doses);
    }

    [Fact]
    public async Task Each_dose_like_type_is_split()
    {
        var tenant = await SeedTenantAsync();
        await LinkedAsync(tenant, RecordType.BGCheck, Two<BGCheckEntity>(tenant, e => (e.Glucose, e.Units) = (100, "mg/dl")));
        await LinkedAsync(tenant, RecordType.DeviceEvent, Two<DeviceEventEntity>(tenant, e => e.EventType = "SiteChange"));
        await LinkedAsync(tenant, RecordType.Note, Two<NoteEntity>(tenant, e => e.Text = "walk"));
        await LinkedAsync(tenant, RecordType.BolusCalculation, Two<BolusCalculationEntity>(tenant, e => e.CarbInput = 30));

        await SplitAsync(tenant);

        (await LinksAsync(tenant)).Should().HaveCount(8).And.OnlyContain(l => l.IsPrimary);
    }

    private T[] Two<T>(Guid tenant, Action<T> values)
        where T : V4TimeSeriesEntityBase, new() =>
        [.. new[] { 0, 20 }.Select(second =>
        {
            var row = new T
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = _at.AddSeconds(second),
                LegacyId = Guid.NewGuid().ToString("N"), App = "Trio",
            };
            values(row);
            return row;
        })];

    private static TempBasalEntity TempBasal(Guid tenant, DateTime at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = at,
        EndTimestamp = at.AddMinutes(30),
        LegacyId = Guid.NewGuid().ToString("N"),
        App = "Trio",
        Rate = 1.5,
        Origin = "Algorithm",
    };

    private static LinkedRecordEntity Link(Guid canonical, BolusEntity bolus, bool isPrimary) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = bolus.TenantId,
        CanonicalId = canonical,
        RecordType = RecordTypeKeys.Key(RecordType.Bolus),
        RecordId = bolus.Id,
        SourceTimestamp = new DateTimeOffset(bolus.Timestamp).ToUnixTimeMilliseconds(),
        DataSource = bolus.DataSource ?? DeduplicationInput.UnknownDataSource,
        IsPrimary = isPrimary,
    };

    /// <summary>Stores <paramref name="records"/> as one group led by the first, linked an hour ago.</summary>
    private async Task LinkedAsync<T>(Guid tenant, RecordType recordType, params T[] records)
        where T : V4TimeSeriesEntityBase
    {
        await using var seed = Context(tenant);
        seed.AddRange(records);
        await seed.SaveChangesAsync();
        var canonical = Guid.CreateVersion7();
        seed.LinkedRecords.AddRange(records.Select((r, i) => new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            CanonicalId = canonical,
            RecordType = RecordTypeKeys.Key(recordType),
            RecordId = r.Id,
            SourceTimestamp = new DateTimeOffset(r.Timestamp).ToUnixTimeMilliseconds(),
            DataSource = r.DataSource ?? DeduplicationInput.UnknownDataSource,
            IsPrimary = i == 0,
        }));
        await DuplicateGroups.FlagAsync(seed, recordType, [.. records.Skip(1).Select(r => r.Id)]);
        await seed.LinkedRecords.Where(l => l.CanonicalId == canonical)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.SysCreatedAt, l => l.SysCreatedAt.AddHours(-1)));
    }

    private async Task SplitAsync(
        Guid tenant, List<string>? log = null, List<Type>? changed = null, TimeSpan? sliceLength = null)
    {
        await using var ctx = Context(tenant);
        var changes = new Mock<IRecordChangePublisher>();
        changes.Setup(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback<RecordsChanged, CancellationToken>((batch, _) =>
            {
                batch.Changes.Should().OnlyContain(c => c.Created.Count == 0 && c.Updated.Count == 0 && c.Deleted.Count == 0);
                changed?.AddRange(batch.Changes.Select(c => c.RecordType));
            })
            .Returns(Task.CompletedTask);
        var reconciler = new DuplicateReconciler(
            ctx.AsFactory(), DeduplicationModules.Linker(ctx.AsFactory()), new ListLogger(log ?? []), changes.Object)
        {
            SliceLength = sliceLength ?? TimeSpan.FromMinutes(5),
        };

        JobCursor? at = null;
        do
            at = await reconciler.SplitHiddenDosesAsync(at);
        while (at is not null);
    }

    private async Task ReconcileAsync(Guid tenant)
    {
        await using var ctx = Context(tenant);
        (await DeduplicationModules.Reconciler(ctx.AsFactory()).ReconcileNewLinksAsync(500, 10, null)).CaughtUp.Should().BeTrue();
    }

    /// <summary>Moves the stamps of the links made in the last <paramref name="since"/> back, so a reconcile reads them now.</summary>
    private async Task AgeLinksAsync(Guid tenant, string by, string since)
    {
        await using var ctx = Context(tenant);
        (await ctx.Database.ExecuteSqlAsync($"""
            UPDATE linked_records SET sys_created_at = sys_created_at - {by}::interval
            WHERE tenant_id = {tenant} AND sys_created_at > now() - {since}::interval
            """)).Should().Be(1, "the split stamped the link of the new group");
    }

    private async Task<List<Guid>> ShownAsync(Guid tenant)
    {
        await using var ctx = Context(tenant);
        return await ctx.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).OrderBy(b => b.Timestamp).Select(b => b.Id).ToListAsync();
    }

    private async Task<List<DateTime>> StampsAsync(Guid tenant)
    {
        await using var ctx = Context(tenant);
        return await ctx.Boluses.AsNoTracking().OrderBy(b => b.Id).Select(b => b.SysUpdatedAt).ToListAsync();
    }

    private async Task<List<LinkedRecordEntity>> LinksAsync(Guid tenant)
    {
        await using var ctx = Context(tenant);
        return await ctx.LinkedRecords.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
    }

    private static BolusEntity Bolus(Guid tenant, DateTime at, string? source = null, string? device = "Trio") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = at,
        LegacyId = Guid.NewGuid().ToString("N"),
        DataSource = source,
        Device = device,
        Insulin = 2.0,
    };

    private static CarbIntakeEntity Carbs(Guid tenant, DateTime at, string source) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = at,
        LegacyId = Guid.NewGuid().ToString("N"),
        DataSource = source,
        Carbs = 30,
    };

    private static DateTime Truncated(DateTime at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerSecond));

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.Retrying);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"hidden-dose-{tenant:N}", "hidden-dose-test");
        return tenant;
    }

    private sealed class ListLogger(List<string> lines) : ILogger<DuplicateReconciler>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information && formatter(state, exception) is var line && line.StartsWith("Split ", StringComparison.Ordinal))
                lines.Add(line);
        }
    }
}
