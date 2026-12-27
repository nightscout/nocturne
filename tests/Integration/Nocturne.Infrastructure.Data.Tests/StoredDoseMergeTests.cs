using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// Stored doses of two sources that an older rule left as two are merged once. Their links are pruned by then, or each
/// leads a group of its own. Against PostgreSQL under the runtime role and Row Level Security.
/// </summary>
[Trait("Category", "Integration")]
public class StoredDoseMergeTests(StoredDoseMergeTests.Database database) : IClassFixture<StoredDoseMergeTests.Database>
{
    public sealed class Database() : MigratedDatabase("stored_dose_merge");

    private static readonly DateTime Day = new(2025, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DosesAndRatesOneStepApartBecomeOne(bool linked)
    {
        var tenant = await SeedTenantAsync();
        await SeedAsync(tenant, linked,
            Bolus(tenant, "a", 0, 1.00), Bolus(tenant, "b", 10, 1.05),
            Bolus(tenant, "a", 3600, 1.00), Bolus(tenant, "b", 3610, 1.10),
            Bolus(tenant, "a", 7200, 2.00), Bolus(tenant, "a", 7210, 2.05),
            Temp(tenant, "a", 0, 1.00), Temp(tenant, "b", 10, 1.05),
            Temp(tenant, "a", 3600, 1.00), Temp(tenant, "b", 3610, 1.10));

        (await RunAsync(tenant)).Should().Be(1);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).OrderBy(b => b.Timestamp).Select(b => b.Insulin).ToListAsync())
            .Should().Equal(1.00, 1.00, 1.10, 2.00, 2.05);
        (await db.TempBasals.AsNoTracking().Where(t => !t.IsDuplicate).OrderBy(t => t.Timestamp).Select(t => t.Rate).ToListAsync())
            .Should().Equal(1.00, 1.00, 1.10);

        (await RunAsync(tenant)).Should().Be(1);
        (await db.Boluses.AsNoTracking().CountAsync(b => !b.IsDuplicate)).Should().Be(5, "a second run changes nothing");
    }

    private const string Tidepool = DataSources.TidepoolConnector;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCopiesTidepoolHoldsOfOneDoseBecomeOne(bool linked)
    {
        var tenant = await SeedTenantAsync();
        BolusEntity[] copies =
            [Bolus(tenant, Tidepool, 0, 1.00), Bolus(tenant, Tidepool, 0, 1.00), Bolus(tenant, Tidepool, 0, 1.00)];
        copies[1].Automatic = true;
        await SeedAsync(tenant, linked,
        [
            .. copies,
            Bolus(tenant, DataSources.NightscoutConnector, 5, 1.00),
            Bolus(tenant, Tidepool, 1, 1.00),
            Bolus(tenant, Tidepool, 0, 1.05),
            Bolus(tenant, "a", 7200, 3.00), Bolus(tenant, "a", 7200, 3.00),
        ]);

        await RunAsync(tenant);

        await using var db = Context(tenant);
        var counted = await db.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).ToListAsync();
        counted.Select(b => (Seconds: (b.Timestamp - Day).TotalSeconds, b.Insulin)).Should()
            .BeEquivalentTo([(0.0, 1.00), (1.0, 1.00), (0.0, 1.05), (7200.0, 3.00), (7200.0, 3.00)]);
        var dose = counted.Single(b => copies.Any(c => c.Id == b.Id)).Id;

        await RunAsync(tenant);

        var again = await db.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).Select(b => b.Id).ToListAsync();
        again.Should().BeEquivalentTo(counted.Select(b => b.Id), "a second run changes nothing").And.Contain(dose);
    }

    /// <summary>A person's own records: the job neither hides one nor hides another record behind one.</summary>
    [Fact]
    public async Task ACopyAPersonEditedDeletedOrRestoredIsLeftAlone()
    {
        var tenant = await SeedTenantAsync();
        BolusEntity Of(int seconds, Action<BolusEntity>? change = null)
        {
            var bolus = Bolus(tenant, Tidepool, seconds, 1.00);
            change?.Invoke(bolus);
            return bolus;
        }

        var restored = Of(10_800);
        var edited = Of(18_000);
        await SeedAsync(tenant, linked: false,
            Of(0, b => b.EditedFields = [nameof(BolusEntity.BolusType)]), Of(0),
            Of(3600, b => b.EditedFields = [nameof(BolusEntity.Timestamp)]), Of(3600),
            Of(7200, b => b.DeletedAt = DateTime.UtcNow), Of(7200),
            restored, Of(10_800),
            Of(14_400), Of(14_400),
            edited, Of(18_000));
        await using (var db = Context(tenant))
        {
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, EntityType = "Bolus", EntityId = restored.Id, Action = "restore",
                CreatedAt = DateTime.UtcNow,
            });
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, EntityType = "Bolus", EntityId = edited.Id, Action = "update",
                ActorSubjectId = Guid.NewGuid(), AuthType = "SessionCookie", ChangesJson = """{"BolusType":{"old":null,"new":"Normal"}}""", CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await RunAsync(tenant);
        await RunAsync(tenant);

        await using var check = Context(tenant);
        (await check.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).OrderBy(b => b.Timestamp).Select(b => b.Timestamp).ToListAsync())
            .Select(at => (int)(at - Day).TotalSeconds).Should().Equal(0, 0, 3600, 3600, 7200, 10_800, 10_800, 14_400, 18_000, 18_000);
        (await check.LinkedRecords.AsNoTracking().CountAsync()).Should().Be(2, "only the last pair was joined");
    }

    /// <summary>
    /// The later copy was stored after the person corrected the dose, so they never saw it. A pump they added changed both
    /// rows of the other dose, which is no decision about either.
    /// </summary>
    [Fact]
    public async Task ACopyStoredAfterACorrectionJoinsIt_AndAnAddedPumpHoldsNothingApart()
    {
        var tenant = await SeedTenantAsync();
        var (corrected, later) = (Bolus(tenant, Tidepool, 0, 1.00), Bolus(tenant, Tidepool, 0, 2.00));
        corrected.EditedFields = [nameof(BolusEntity.Insulin)];
        BolusEntity[] ofPump = [Bolus(tenant, Tidepool, 3600, 3.00), Bolus(tenant, Tidepool, 3600, 3.00)];
        await SeedAsync(tenant, linked: true, [later, corrected, .. ofPump]);
        await using (var db = Context(tenant))
        {
            MutationAuditLogEntity Update(Guid bolus, string changes) => new()
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, EntityType = "Bolus", EntityId = bolus, Action = "update",
                ActorSubjectId = Guid.NewGuid(), AuthType = "SessionCookie", ChangesJson = changes, CreatedAt = DateTime.UtcNow.AddDays(-40),
            };
            db.MutationAuditLog.Add(Update(corrected.Id, """{"Insulin":{"old":2,"new":1}}"""));
            db.MutationAuditLog.AddRange(ofPump.Select(b => Update(b.Id, """{"PatientDeviceId":{"old":null,"new":"a"}}""")));
            await db.SaveChangesAsync();
        }

        await RunAsync(tenant);

        await using var check = Context(tenant);
        (await check.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).OrderBy(b => b.Timestamp).Select(b => b.Insulin).ToListAsync())
            .Should().Equal(1.00, 3.00);
    }

    [Fact]
    public async Task ACopyHiddenBehindAnotherSourcesDriftedRecordTakesTheOthersIn()
    {
        var tenant = await SeedTenantAsync();
        var (lead, hidden, apart) = (Bolus(tenant, "mylife-connector", 0, 1.00), Bolus(tenant, Tidepool, 300, 1.00), Bolus(tenant, Tidepool, 300, 1.00));
        await SeedAsync(tenant, linked: true, lead, hidden, apart);
        await JoinAsync(tenant, lead.Id, hidden.Id);

        await RunAsync(tenant);

        await using var check = Context(tenant);
        (await check.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).Select(b => b.Id).ToListAsync()).Should().Equal(lead.Id);
    }

    /// <summary>
    /// Another source's drifted entry leads the group of the first copy. Only what Tidepool holds twice is joined: carbs of
    /// two other sources that were left apart are no matter of this walk.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCopiesTidepoolHoldsOfOneCarbEntryBecomeOne(bool linked)
    {
        var tenant = await SeedTenantAsync();
        var (lead, first) = (Carbs(tenant, "mylife-connector", 0, 45), Carbs(tenant, Tidepool, 300, 45));
        await SeedAsync(tenant, linked: true, lead, first);
        await JoinAsync(tenant, lead.Id, first.Id);
        await SeedAsync(tenant, linked,
            Carbs(tenant, Tidepool, 300, 45), Carbs(tenant, Tidepool, 320, 45),
            Carbs(tenant, Tidepool, 7200, 30), Carbs(tenant, Tidepool, 7200, 30),
            Carbs(tenant, Tidepool, 10_800, 30), Carbs(tenant, Tidepool, 10_860, 30),
            Carbs(tenant, "a", 14_400, 20), Carbs(tenant, "b", 14_410, 20));

        async Task ShouldCountAsync()
        {
            await using var db = Context(tenant);
            (await db.CarbIntakes.AsNoTracking().Where(c => !c.IsDuplicate).OrderBy(c => c.Timestamp).ToListAsync())
                .Select(c => ((int)(c.Timestamp - Day).TotalSeconds, c.Carbs))
                .Should().Equal((0, 45), (7200, 30), (10_800, 30), (10_860, 30), (14_400, 20), (14_410, 20));
        }

        await RunAsync(tenant);
        await ShouldCountAsync();
        await RunAsync(tenant);
        await ShouldCountAsync();
    }

    [Fact]
    public async Task ACarbEntryAPersonHeldOrAddedFoodsTo_StaysTheOneShown()
    {
        var tenant = await SeedTenantAsync();
        CarbIntakeEntity Of(int seconds, Action<CarbIntakeEntity>? change = null)
        {
            var carbs = Carbs(tenant, Tidepool, seconds, 45);
            change?.Invoke(carbs);
            return carbs;
        }

        var (corrected, withFoods, plain) = (Of(0, c => (c.Carbs, c.EditedFields) = (30, [nameof(CarbIntakeEntity.Carbs)])), Of(3600), Of(3600));
        if (withFoods.Id.CompareTo(plain.Id) < 0)
            (withFoods, plain) = (plain, withFoods);
        await SeedAsync(tenant, linked: false,
            corrected, Of(0), plain, withFoods,
            Of(7200, c => c.EditedFields = [nameof(CarbIntakeEntity.AbsorptionTime)]), Of(7200));
        await using (var db = Context(tenant))
        {
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, EntityType = "CarbIntake", EntityId = corrected.Id, Action = "update",
                ActorSubjectId = Guid.NewGuid(), AuthType = "SessionCookie", ChangesJson = """{"Carbs":{"old":45,"new":30}}""",
                CreatedAt = DateTime.UtcNow.AddDays(-40),
            });
            db.TreatmentFoods.Add(new TreatmentFoodEntity { Id = Guid.CreateVersion7(), TenantId = tenant, CarbIntakeId = withFoods.Id, Carbs = 45 });
            await db.SaveChangesAsync();
        }

        await RunAsync(tenant);

        await using var check = Context(tenant);
        var shown = await check.CarbIntakes.AsNoTracking().Where(c => !c.IsDuplicate).ToListAsync();
        shown.Select(c => c.Id).Should().Contain([corrected.Id, withFoods.Id]);
        shown.Should().HaveCount(4, "nothing says when a person changed the absorption of the last entry");
    }

    /// <summary>The first two of a row of entries are one already; the third is close to the hidden one only.</summary>
    [Fact]
    public async Task ARowOfStoredCarbsIsNotJoinedFromEndToEnd()
    {
        var tenant = await SeedTenantAsync();
        var row = new[] { 0, 25, 50 }.Select(at => Carbs(tenant, Tidepool, at, 4)).ToArray();
        await SeedAsync(tenant, linked: true, row);
        await JoinAsync(tenant, row[0].Id, row[1].Id);

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.CarbIntakes.CountAsync(c => !c.IsDuplicate)).Should().Be(2);
    }

    [Theory]
    [InlineData("mylife-connector", true, false)]
    [InlineData("mylife-connector", false, true)]
    [InlineData(Tidepool, true, false)]
    public async Task ACopyWithFoods_DoesNotTakeTheLeadFromAnEntryAPersonChanged(string source, bool changed, bool hasFoods)
    {
        var tenant = await SeedTenantAsync();
        foreach (var hour in new[] { 0, 1, 2, 3 })
        {
            var at = hour * 3600;
            var (lead, hidden, withFoods) = (Carbs(tenant, source, at, 45), Carbs(tenant, Tidepool, at, 45), Carbs(tenant, Tidepool, at, 45));
            if (changed)
                (lead.Carbs, lead.EditedFields) = (60, [nameof(CarbIntakeEntity.Carbs)]);
            await SeedAsync(tenant, linked: true, lead, hidden, withFoods);
            await JoinAsync(tenant, lead.Id, hidden.Id);
            await using (var db = Context(tenant))
            {
                if (changed)
                    db.MutationAuditLog.Add(new MutationAuditLogEntity
                    {
                        Id = Guid.CreateVersion7(), TenantId = tenant, EntityType = "CarbIntake", EntityId = lead.Id, Action = "update",
                        ActorSubjectId = Guid.NewGuid(), AuthType = "SessionCookie", ChangesJson = """{"Carbs":{"old":45,"new":60}}""",
                        CreatedAt = DateTime.UtcNow.AddDays(-40),
                    });
                Guid[] given = hasFoods ? [withFoods.Id, lead.Id] : [withFoods.Id];
                db.TreatmentFoods.AddRange(given.Select(id =>
                    new TreatmentFoodEntity { Id = Guid.CreateVersion7(), TenantId = tenant, CarbIntakeId = id, Carbs = 45 }));
                await db.SaveChangesAsync();
            }

            await RunAsync(tenant);

            await using var check = Context(tenant);
            (await check.CarbIntakes.AsNoTracking().Where(c => !c.IsDuplicate && c.Timestamp == lead.Timestamp).Select(c => c.Id).ToListAsync())
                .Should().Equal(lead.Id);
        }
    }

    /// <summary>One slice per page, so each resumes from the cursor of the one before, across both types.</summary>
    [Fact]
    public async Task ALongHistoryIsWalkedInSlicesAndNoneIsLeftOut()
    {
        var tenant = await SeedTenantAsync();
        const int pairs = LinkedRecordTypes.PageSize / 2 + 50;
        await SeedAsync(tenant, linked: false,
        [
            .. Enumerable.Range(0, pairs).SelectMany(i => new object[]
            {
                Bolus(tenant, "a", 1 + i * 3600, 1.00), Bolus(tenant, "b", i * 3600 + 11, 1.05),
            }),
            Bolus(tenant, "a", 0, 7),
            Temp(tenant, "a", 0, 1.00), Temp(tenant, "b", 10, 1.05),
        ]);

        (await RunAsync(tenant, TimeSpan.Zero)).Should().Be(4, "two pages of boluses, one of temp basals, and the end");

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().CountAsync(b => !b.IsDuplicate)).Should().Be(pairs + 1);
        (await db.TempBasals.AsNoTracking().CountAsync(t => !t.IsDuplicate)).Should().Be(1);
    }

    /// <summary>The first page fails. It stops the walk, or is passed over when asked and the next page still merges.</summary>
    [Fact]
    public async Task AStepThatFailsIsPassedOverOnlyWhenAsked()
    {
        var tenant = await SeedTenantAsync();
        await SeedAsync(tenant, linked: false,
        [
            Bolus(tenant, "a", -86_400, 1.00), Bolus(tenant, "b", -86_390, 1.05),
            .. Enumerable.Range(0, LinkedRecordTypes.PageSize).Select(i => Bolus(tenant, "a", i * 3600, 1.00)),
            Bolus(tenant, "b", (LinkedRecordTypes.PageSize - 1) * 3600 + 10, 1.05),
        ]);

        async Task<JobCursor?> RunAsync(bool skip)
        {
            await using var db = TestContexts.Context(
                database.AppConnectionString, tenant, [new FailsFirstLinkRead()], TestContexts.Retrying);
            return await DeduplicationModules.Reconciler(db.AsFactory()).MergeStoredDosesAsync(null, skipFailingSteps: skip);
        }

        await ((Func<Task>)(() => RunAsync(skip: false))).Should().ThrowAsync<InvalidOperationException>();
        await using var check = Context(tenant);
        (await check.Boluses.AsNoTracking().CountAsync(b => b.IsDuplicate)).Should().Be(0);

        (await RunAsync(skip: true)).Should().BeNull();
        (await check.Boluses.AsNoTracking().Where(b => b.IsDuplicate).Select(b => b.Timestamp).ToListAsync())
            .Should().ContainSingle().Which.Should().BeAfter(Day, "the pair of the first page was passed over");
    }

    private sealed class FailsFirstLinkRead : DbCommandInterceptor
    {
        private bool _failed;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (_failed || !command.CommandText.Contains("FROM linked_records"))
                return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            _failed = true;
            throw new InvalidOperationException("The first read of links fails.");
        }
    }

    [Fact]
    public async Task AnotherTenantsDosesAreLeftAlone()
    {
        var (mine, theirs) = (await SeedTenantAsync(), await SeedTenantAsync());
        await SeedAsync(theirs, linked: false, Bolus(theirs, "a", 0, 1.00), Bolus(theirs, "b", 10, 1.05));

        await RunAsync(mine);

        await using var db = Context(theirs);
        (await db.Boluses.AsNoTracking().CountAsync(b => !b.IsDuplicate)).Should().Be(2);
    }

    /// <summary>Runs every slice as the scheduler would, and returns how many it took.</summary>
    private async Task<int> RunAsync(Guid tenant, TimeSpan? slice = null)
    {
        JobCursor? cursor = null;
        for (var slices = 1; ; slices++)
        {
            await using var db = Context(tenant);
            var contexts = db.AsFactory();
            var reconciler = new DuplicateReconciler(
                contexts, DeduplicationModules.Linker(contexts), NullLogger<DuplicateReconciler>.Instance)
            {
                MergeSliceLength = slice ?? TimeSpan.FromMinutes(5),
            };
            cursor = await reconciler.MergeStoredDosesAsync(cursor, skipFailingSteps: false);
            if (cursor is null)
                return slices;
        }
    }

    private static BolusEntity Bolus(Guid tenant, string source, int seconds, double insulin) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = Day.AddSeconds(seconds),
        LegacyId = Guid.NewGuid().ToString("N"),
        DataSource = source,
        Insulin = insulin,
    };

    private async Task JoinAsync(Guid tenant, Guid lead, Guid hidden)
    {
        await using var db = Context(tenant);
        var group = (await db.LinkedRecords.AsNoTracking().SingleAsync(l => l.RecordId == lead)).CanonicalId;
        await db.LinkedRecords.Where(l => l.RecordId == hidden)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.CanonicalId, group).SetProperty(l => l.IsPrimary, false));
        await db.Boluses.Where(b => b.Id == hidden).ExecuteUpdateAsync(s => s.SetProperty(b => b.IsDuplicate, true));
        await db.CarbIntakes.Where(c => c.Id == hidden).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsDuplicate, true));
    }

    private static CarbIntakeEntity Carbs(Guid tenant, string source, int seconds, double carbs) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = Day.AddSeconds(seconds),
        LegacyId = Guid.NewGuid().ToString("N"),
        DataSource = source,
        Carbs = carbs,
    };

    private static TempBasalEntity Temp(Guid tenant, string source, int seconds, double rate) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = Day.AddSeconds(seconds),
        EndTimestamp = Day.AddSeconds(seconds).AddMinutes(30),
        LegacyId = Guid.NewGuid().ToString("N"),
        DataSource = source,
        Rate = rate,
        Origin = "Manual",
    };

    private async Task SeedAsync(Guid tenant, bool linked, params object[] rows)
    {
        await using var db = Context(tenant);
        db.AddRange(rows);
        if (linked)
        {
            db.LinkedRecords.AddRange(rows.Select(row => row switch
            {
                BolusEntity b => Link(tenant, RecordType.Bolus, b.Id, b.Timestamp, b.DataSource!),
                CarbIntakeEntity c => Link(tenant, RecordType.CarbIntake, c.Id, c.Timestamp, c.DataSource!),
                TempBasalEntity t => Link(tenant, RecordType.TempBasal, t.Id, t.Timestamp, t.DataSource!),
                _ => throw new ArgumentOutOfRangeException(nameof(rows)),
            }));
        }

        await db.SaveChangesAsync();
        var stored = DateTime.UtcNow.AddDays(-30);
        await db.Boluses.IncludingDeleted().ExecuteUpdateAsync(s => s.SetProperty(b => b.SysCreatedAt, stored));
        await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.SysCreatedAt, stored));
        await db.TempBasals.ExecuteUpdateAsync(s => s.SetProperty(t => t.SysCreatedAt, stored));
    }

    private static LinkedRecordEntity Link(Guid tenant, RecordType type, Guid record, DateTime at, string source) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        CanonicalId = Guid.CreateVersion7(),
        RecordType = RecordTypeKeys.Key(type),
        RecordId = record,
        SourceTimestamp = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        DataSource = source,
        IsPrimary = true,
    };

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.Retrying);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"dose-merge-{tenant:N}", "stored-dose-merge-test");
        return tenant;
    }
}
