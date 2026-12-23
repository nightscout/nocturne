using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="TombstoneStore.DeleteAsync"/> on PostgreSQL under the runtime role and Row Level
/// Security: a repeat delete moves the history stamp of a document's tombstones, and a permanent
/// delete erases them, their links and their audit payloads, leaving only data-free blocks that a
/// re-upload's dedup still honours.
/// </summary>
[Trait("Category", "Integration")]
public class TombstoneStorePostgresTests(TombstoneStorePostgresTests.Database database)
    : IClassFixture<TombstoneStorePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("tombstone_store");

    private static readonly DateTime LongAgo = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant).AttributedTo(User());

    private TombstoneStore Store(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    private TombstoneStore SystemStore(Guid tenant) =>
        new(new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant)));

    private static IQueryable<MutationAuditLogEntity> Deletes(NocturneDbContext db, params Guid[] ids) =>
        db.MutationAuditLog.Where(a => a.Action == "delete" && a.EntityId != null && ids.Contains(a.EntityId.Value));

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        return tenant;
    }

    /// <summary>A deleted meal, by the user unless <paramref name="byUser"/> is false: a bolus and its carbs under one correlation, both stamped long ago.</summary>
    private async Task<(StoredTombstone Bolus, Guid Carbs)> SeedDeletedMealAsync(Guid tenant, string legacyId, bool byUser = true)
    {
        var correlation = Guid.CreateVersion7();
        var bolus = new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            LegacyId = legacyId,
            DataSource = "loop",
            CorrelationId = correlation,
            Timestamp = LongAgo,
            Insulin = 2,
            DeletedAt = LongAgo,
        };
        var carbs = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            LegacyId = legacyId,
            DataSource = "loop",
            CorrelationId = correlation,
            Timestamp = LongAgo,
            Carbs = 30,
            DeletedAt = LongAgo,
        };
        await using (var db = Context(tenant))
        {
            db.Boluses.Add(bolus);
            db.CarbIntakes.Add(carbs);
            db.Entry(bolus).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = byUser;
            db.Entry(carbs).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = byUser;
            db.LinkedRecords.Add(new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                CanonicalId = Guid.CreateVersion7(),
                RecordType = "bolus",
                RecordId = bolus.Id,
                SourceTimestamp = 0,
                DataSource = "loop",
                IsPrimary = true,
                SysCreatedAt = LongAgo,
            });
            foreach (var (type, id) in new[] { (typeof(BolusEntity), bolus.Id), (typeof(CarbIntakeEntity), carbs.Id) })
            {
                db.MutationAuditLog.Add(MutationAuditLogEntity.Create(
                    tenant, User(), MutationAuditInterceptor.EntityName(type),
                    AuditedEntityIds.Recorded(type, id, null), "create", """{"insulin":2,"carbs":30}""", LongAgo));
            }

            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE boluses SET sys_updated_at = {0} WHERE id = {1}; UPDATE carb_intakes SET sys_updated_at = {0} WHERE id = {2};",
                LongAgo, bolus.Id, carbs.Id);
        }

        return (new StoredTombstone("boluses", bolus.Id, correlation, DeletedByUser: byUser), carbs.Id);
    }

    [Fact]
    public async Task DeleteAsync_AnIdThatNamesNothing_IsNotADocument()
    {
        var tenant = await SeedTenantAsync();

        (await Store(tenant).DeleteAsync(
                V3Collection.Treatments, permanent: false, _ => Task.FromResult(false),
                _ => Task.FromResult<IReadOnlyList<StoredTombstone>>([]), CancellationToken.None))
            .Should().BeFalse();
    }

    [Fact]
    public async Task DeleteAsync_ARepeatDelete_MovesTheStampOfTheDocumentsTombstones()
    {
        var tenant = await SeedTenantAsync();
        var (bolus, carbs) = await SeedDeletedMealAsync(tenant, "repeat-meal");

        (await Store(tenant).DeleteAsync(
                V3Collection.Treatments, permanent: false, _ => Task.FromResult(false),
                _ => Task.FromResult<IReadOnlyList<StoredTombstone>>([bolus]), CancellationToken.None))
            .Should().BeTrue();

        await using var db = Context(tenant);
        (await db.Boluses.IncludingDeleted().SingleAsync(b => b.Id == bolus.Id)).SysUpdatedAt.Should().BeAfter(LongAgo);
        (await db.CarbIntakes.IncludingDeleted().SingleAsync(c => c.Id == carbs)).SysUpdatedAt
            .Should().BeAfter(LongAgo, "the carbs are the other half of the same document");
        (await Deletes(db, bolus.Id, carbs).AnyAsync()).Should().BeFalse("the user had already deleted both rows");
    }

    [Fact]
    public async Task DeleteAsync_AUsersRepeatDeleteOfASystemDelete_MakesItTheUsers()
    {
        var tenant = await SeedTenantAsync();
        var (bolus, carbs) = await SeedDeletedMealAsync(tenant, "swept-meal", byUser: false);

        (await Store(tenant).DeleteAsync(
                V3Collection.Treatments, permanent: false, _ => Task.FromResult(false),
                _ => Task.FromResult<IReadOnlyList<StoredTombstone>>([bolus]), CancellationToken.None))
            .Should().BeTrue();

        await using var db = Context(tenant);
        (await db.Boluses.IncludingDeleted().Where(b => b.Id == bolus.Id)
                .Select(b => EF.Property<bool>(b, NocturneDbContext.DeletedByUserProperty)).SingleAsync())
            .Should().BeTrue();
        (await db.CarbIntakes.IncludingDeleted().Where(c => c.Id == carbs)
                .Select(c => EF.Property<bool>(c, NocturneDbContext.DeletedByUserProperty)).SingleAsync())
            .Should().BeTrue("the carbs are the other half of the same document");
        (await Deletes(db, bolus.Id, carbs).Select(a => new { a.EntityId, a.ChangesJson }).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(a => a.ChangesJson != null, "the delete records what it deleted, as a first delete does");
        (await db.GetBlockingLegacyIdsAsync<BolusEntity>(["swept-meal"])).DeletedByUser.Should().BeEquivalentTo(["swept-meal"]);
    }

    [Fact]
    public async Task DeleteAsync_ASystemRepeatDelete_LeavesTheFlagAndWritesNoAudit()
    {
        var tenant = await SeedTenantAsync();
        var (bolus, carbs) = await SeedDeletedMealAsync(tenant, "swept-twice", byUser: false);

        await SystemStore(tenant).DeleteAsync(
            V3Collection.Treatments, permanent: false, _ => Task.FromResult(false),
            _ => Task.FromResult<IReadOnlyList<StoredTombstone>>([bolus]), CancellationToken.None);

        await using var db = Context(tenant);
        var row = await db.Boluses.IncludingDeleted().Where(b => b.Id == bolus.Id)
            .Select(b => new { b.SysUpdatedAt, ByUser = EF.Property<bool>(b, NocturneDbContext.DeletedByUserProperty) })
            .SingleAsync();
        row.ByUser.Should().BeFalse();
        row.SysUpdatedAt.Should().BeAfter(LongAgo);
        (await Deletes(db, bolus.Id, carbs).AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteAsync_ARepeatDeleteOfASpan_MovesItsHistoryStamp()
    {
        var tenant = await SeedTenantAsync();
        var span = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Category = "Override",
            State = "Active",
            StartTimestamp = LongAgo,
            LegacyId = "repeat-override",
            DeletedAt = LongAgo,
        };
        await using (var db = Context(tenant))
        {
            db.StateSpans.Add(span);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("UPDATE state_spans SET updated_at = {0}, sys_updated_at = {0} WHERE id = {1}", LongAgo, span.Id);
        }

        await Store(tenant).DeleteAsync(
            V3Collection.Treatments, permanent: false, _ => Task.FromResult(false),
            _ => Task.FromResult<IReadOnlyList<StoredTombstone>>([new StoredTombstone("state_spans", span.Id, null, true)]),
            CancellationToken.None);

        await using var read = Context(tenant);
        (await read.StateSpans.IncludingDeleted().SingleAsync(s => s.Id == span.Id)).SysUpdatedAt.Should().BeAfter(LongAgo);
    }

    [Fact]
    public async Task DeleteAsync_ALiveDocument_LeavesItsFreshTombstonesAlone()
    {
        var tenant = await SeedTenantAsync();
        var (bolus, _) = await SeedDeletedMealAsync(tenant, "live-meal");

        (await Store(tenant).DeleteAsync(
                V3Collection.Treatments, permanent: false, _ => Task.FromResult(true),
                _ => Task.FromResult<IReadOnlyList<StoredTombstone>>([bolus]), CancellationToken.None))
            .Should().BeTrue();

        await using var db = Context(tenant);
        (await db.Boluses.IncludingDeleted().SingleAsync(b => b.Id == bolus.Id)).SysUpdatedAt.Should().Be(LongAgo);
    }

    [Fact]
    public async Task DeleteAsync_Permanent_ErasesTheDocumentAndLeavesOnlyDataFreeBlocks()
    {
        var tenant = await SeedTenantAsync();
        var (bolus, carbs) = await SeedDeletedMealAsync(tenant, "erased-meal");
        Guid otherTypeAudit, otherIdAudit;
        await using (var seed = Context(tenant))
        {
            var otherType = MutationAuditLogEntity.Create(
                tenant, User(), "Note", bolus.Id, "create", """{"text":"kept"}""", LongAgo);
            var otherId = MutationAuditLogEntity.Create(
                tenant, User(), MutationAuditInterceptor.EntityName(typeof(BolusEntity)),
                Guid.CreateVersion7(), "create", """{"insulin":1}""", LongAgo);
            seed.MutationAuditLog.AddRange(otherType, otherId);
            await seed.SaveChangesAsync();
            (otherTypeAudit, otherIdAudit) = (otherType.Id, otherId.Id);
        }

        (await Store(tenant).DeleteAsync(
                V3Collection.Treatments, permanent: true, _ => Task.FromResult(false),
                _ => Task.FromResult<IReadOnlyList<StoredTombstone>>([bolus]), CancellationToken.None))
            .Should().BeTrue();

        await using var db = Context(tenant);
        (await db.Boluses.IncludingDeleted().AnyAsync(b => b.Id == bolus.Id)).Should().BeFalse();
        (await db.CarbIntakes.IncludingDeleted().AnyAsync(c => c.Id == carbs)).Should().BeFalse();
        (await db.LinkedRecords.AnyAsync(l => l.RecordId == bolus.Id)).Should().BeFalse();

        var audit = await db.MutationAuditLog
            .Where(a => a.EntityType != "Note" && (a.EntityId == bolus.Id || a.EntityId == carbs))
            .Select(a => new { a.EntityId, a.Action, a.ChangesJson })
            .ToListAsync();
        audit.Should().OnlyContain(a => a.ChangesJson == null);
        (await db.MutationAuditLog.Where(a => a.Id == otherTypeAudit || a.Id == otherIdAudit).Select(a => a.ChangesJson).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(changes => changes != null, "only the erased records' own audit loses its payload");
        audit.Where(a => a.Action == TombstoneStore.PermanentDeleteAction).Select(a => a.EntityId)
            .Should().BeEquivalentTo([bolus.Id, carbs]);

        var blocks = await db.RecreationBlocks.Select(b => new { b.RecordTable, b.KeyKind, b.Key, b.DataSource }).ToListAsync();
        blocks.Should().Contain(
        [
            new { RecordTable = "boluses", KeyKind = RecreationBlockKind.LegacyId, Key = "erased-meal", DataSource = (string?)"loop" },
            new { RecordTable = "boluses", KeyKind = RecreationBlockKind.Id, Key = bolus.Id.ToString(), DataSource = (string?)"loop" },
            new { RecordTable = "carb_intakes", KeyKind = RecreationBlockKind.LegacyId, Key = "erased-meal", DataSource = (string?)"loop" },
        ]);

        var held = await db.GetBlockingLegacyIdsAsync<BolusEntity>(["erased-meal"]);
        held.DeletedByUser.Should().BeEquivalentTo(["erased-meal"]);
    }

    [Fact]
    public async Task DeleteAsync_PermanentOfADocumentTheSystemDeleted_StillLeavesItsBlocks()
    {
        var tenant = await SeedTenantAsync();
        var (bolus, _) = await SeedDeletedMealAsync(tenant, "system-erased-meal", byUser: false);

        (await Store(tenant).DeleteAsync(
                V3Collection.Treatments, permanent: true, _ => Task.FromResult(false),
                _ => Task.FromResult<IReadOnlyList<StoredTombstone>>([bolus]), CancellationToken.None))
            .Should().BeTrue();

        await using var db = Context(tenant);
        (await db.Boluses.IncludingDeleted().AnyAsync(b => b.Id == bolus.Id)).Should().BeFalse();
        (await db.RecreationBlocks.Where(b => b.Key == "system-erased-meal").Select(b => b.RecordTable).ToListAsync())
            .Should().BeEquivalentTo(["boluses", "carb_intakes"], "the user asked for the erasure, whoever deleted the rows");
    }

    /// <summary>
    /// A deleted device status at <paramref name="at"/>, stored as an APS snapshot, its extras and its sensor state report.
    /// </summary>
    private async Task<(StoredTombstone Aps, Guid Extras, Guid Report)> SeedDeletedStatusAsync(
        Guid tenant, string legacyId, DateTime at, Guid? correlationId = null)
    {
        var correlation = correlationId ?? Guid.CreateVersion7();
        var aps = new ApsSnapshotEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            LegacyId = legacyId,
            CorrelationId = correlation,
            Timestamp = at,
            AidAlgorithm = "OpenAps",
            DeletedAt = LongAgo,
        };
        var extras = new DeviceStatusExtrasEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            CorrelationId = correlation,
            Timestamp = at,
            ExtrasJson = """{"xdripjs":{"state":6}}""",
            DeletedAt = LongAgo,
        };
        var report = Report(tenant, correlation, at);
        await using var db = Context(tenant);
        db.ApsSnapshots.Add(aps);
        db.DeviceStatusExtras.Add(extras);
        db.SensorStateReports.Add(report);
        db.Entry(aps).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
        db.Entry(extras).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
        db.Entry(report).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
        await db.SaveChangesAsync();
        return (new StoredTombstone("aps_snapshots", aps.Id, correlation, DeletedByUser: true), extras.Id, report.Id);
    }

    private static SensorStateReportEntity Report(Guid tenant, Guid correlation, DateTime at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        CorrelationId = correlation,
        Timestamp = at,
        State = "Ok",
        ReportedField = "xdripjs.state",
        ReportedValue = "6",
        DeletedAt = LongAgo,
    };

    private static Task<bool> EraseStatusAsync(TombstoneStore store, params StoredTombstone[] rows) =>
        store.DeleteAsync(
            V3Collection.DeviceStatus, permanent: true, _ => Task.FromResult(false),
            _ => Task.FromResult<IReadOnlyList<StoredTombstone>>(rows), CancellationToken.None);

    /// <summary>A deleted override span and a deleted copy of it from another source, in one duplicate group.</summary>
    private async Task<(StoredTombstone Span, Guid Copy)> SeedDeletedOverrideAsync(Guid tenant, string legacyId)
    {
        StateSpanEntity Span(string source, string key) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Category = "Override",
            State = "Custom",
            Source = source,
            StartTimestamp = LongAgo,
            LegacyId = key,
            DeletedAt = LongAgo,
        };
        var span = Span("loop://phone", legacyId);
        var copy = Span("other-source", legacyId + "-copy");
        var canonical = Guid.CreateVersion7();
        await using var db = Context(tenant);
        db.StateSpans.AddRange(span, copy);
        foreach (var row in new[] { span, copy })
        {
            db.LinkedRecords.Add(new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                CanonicalId = canonical,
                RecordType = LinkedRecordTypes.LinkedRecordTypeKeyOf(typeof(StateSpanEntity))!,
                RecordId = row.Id,
                SourceTimestamp = 0,
                DataSource = row.Source!,
                IsPrimary = row == span,
                SysCreatedAt = LongAgo,
            });
        }

        await db.SaveChangesAsync();
        return (new StoredTombstone("state_spans", span.Id, null, DeletedByUser: true), copy.Id);
    }

    [Fact]
    public async Task DeleteAsync_PermanentOfADeviceStatusWithItsOverride_ErasesTheSpanAndLeavesTheOtherSourcesCopy()
    {
        var tenant = await SeedTenantAsync();
        var (aps, _, _) = await SeedDeletedStatusAsync(tenant, "erased-with-override", LongAgo);
        var (span, copy) = await SeedDeletedOverrideAsync(tenant, "erased-with-override");

        (await EraseStatusAsync(Store(tenant), aps, span)).Should().BeTrue();

        await using var db = Context(tenant);
        (await db.StateSpans.IncludingDeleted().Select(s => s.Id).ToListAsync()).Should().Equal(copy);
        (await db.LinkedRecords.Select(l => l.RecordId).ToListAsync()).Should().Equal(copy);
        (await db.MutationAuditLog.CountAsync(a => a.EntityId == span.Id && a.Action == TombstoneStore.PermanentDeleteAction))
            .Should().Be(1);
    }

    [Fact]
    public async Task DeleteAsync_PermanentOfADeviceStatusThatFailsOnItsOverride_ErasesNeither()
    {
        var tenant = await SeedTenantAsync();
        var (aps, extras, report) = await SeedDeletedStatusAsync(tenant, "kept-with-override", LongAgo);
        var (span, _) = await SeedDeletedOverrideAsync(tenant, "kept-with-override");
        await RefuseErasuresForAsync(tenant, "state_spans");

        var erase = () => EraseStatusAsync(Store(tenant), aps, span);

        await erase.Should().ThrowAsync<PostgresException>().WithMessage("*erasure refused for the test*");
        (await StoredAsync(tenant, aps.Id, extras, report)).Should().Be((true, true, true));
        await using var db = Context(tenant);
        (await db.StateSpans.IncludingDeleted().AnyAsync(s => s.Id == span.Id)).Should().BeTrue();
        (await db.RecreationBlocks.AnyAsync()).Should().BeFalse();
    }

    /// <summary>Which of the status's rows are stored, deleted or not.</summary>
    private async Task<(bool Aps, bool Extras, bool Report)> StoredAsync(Guid tenant, Guid aps, Guid extras, Guid report)
    {
        await using var db = Context(tenant);
        return (
            await db.ApsSnapshots.IncludingDeleted().AnyAsync(e => e.Id == aps),
            await db.DeviceStatusExtras.IncludingDeleted().AnyAsync(e => e.Id == extras),
            await db.SensorStateReports.IncludingDeleted().AnyAsync(e => e.Id == report));
    }

    [Fact]
    public async Task DeleteAsync_PermanentOfADeviceStatus_ErasesItsSensorStateReport()
    {
        var tenant = await SeedTenantAsync();
        var (aps, extras, report) = await SeedDeletedStatusAsync(tenant, "erased-status", LongAgo);
        var (other, otherExtras, otherReport) = await SeedDeletedStatusAsync(tenant, "other-status", LongAgo);

        (await EraseStatusAsync(Store(tenant), aps)).Should().BeTrue();

        (await StoredAsync(tenant, aps.Id, extras, report)).Should().Be((false, false, false));
        (await StoredAsync(tenant, other.Id, otherExtras, otherReport)).Should().Be((true, true, true), "it is another document");
        await using var db = Context(tenant);
        (await db.MutationAuditLog.Where(a => a.EntityId == report && a.Action == TombstoneStore.PermanentDeleteAction)
                .Select(a => a.ChangesJson).ToListAsync())
            .Should().ContainSingle().Which.Should().BeNull("the erasure is recorded without its data");
        (await db.GetBlockingLegacyIdsAsync<ApsSnapshotEntity>(["erased-status"])).DeletedByUser
            .Should().BeEquivalentTo(["erased-status"], "the status keeps its re-creation block");
    }

    [Fact]
    public async Task DeleteAsync_PermanentOfADeviceStatusWithAnEmptyCorrelation_LeavesTheOthersThatHaveOne()
    {
        var tenant = await SeedTenantAsync();
        var (aps, _, _) = await SeedDeletedStatusAsync(tenant, "erased-uncorrelated", LongAgo, Guid.Empty);
        var (other, otherExtras, otherReport) = await SeedDeletedStatusAsync(tenant, "other-uncorrelated", LongAgo, Guid.Empty);

        (await EraseStatusAsync(Store(tenant), aps)).Should().BeTrue();

        await using (var db = Context(tenant))
            (await db.ApsSnapshots.IncludingDeleted().AnyAsync(e => e.Id == aps.Id)).Should().BeFalse();
        (await StoredAsync(tenant, other.Id, otherExtras, otherReport)).Should().Be((true, true, true), "an empty correlation links nothing");
    }

    [Fact]
    public async Task DeleteAsync_PermanentOfADeviceStatusThatFailsOnItsReport_ErasesNeither()
    {
        var tenant = await SeedTenantAsync();
        var (aps, extras, report) = await SeedDeletedStatusAsync(tenant, "kept-status", LongAgo);
        await RefuseErasuresForAsync(tenant, "sensor_state_reports");

        var erase = () => EraseStatusAsync(Store(tenant), aps);

        await erase.Should().ThrowAsync<PostgresException>().WithMessage("*erasure refused for the test*");
        (await StoredAsync(tenant, aps.Id, extras, report)).Should().Be((true, true, true));
        await using var db = Context(tenant);
        (await db.RecreationBlocks.AnyAsync()).Should().BeFalse("the blocks roll back with the erasure");
    }

    [Fact]
    public async Task DeleteAsync_ARepeatDeleteOfADeviceStatus_KeepsItsSensorStateReport()
    {
        var tenant = await SeedTenantAsync();
        var (aps, extras, report) = await SeedDeletedStatusAsync(tenant, "repeat-status", LongAgo);

        (await Store(tenant).DeleteAsync(
                V3Collection.DeviceStatus, permanent: false, _ => Task.FromResult(false),
                _ => Task.FromResult<IReadOnlyList<StoredTombstone>>([aps]), CancellationToken.None))
            .Should().BeTrue();

        (await StoredAsync(tenant, aps.Id, extras, report)).Should().Be((true, true, true));
    }

    /// <summary>
    /// Statuses once stored in one batch can share a correlation id, so a clamped member's erasure must not
    /// reach a report its clamp hides: that report is of a status the member cannot read.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_PermanentByAClampedMember_ErasesTheReportItCanReadAndNoHiddenOne()
    {
        var tenant = await SeedTenantAsync();
        var (aps, extras, report) = await SeedDeletedStatusAsync(tenant, "clamped-status", DateTime.UtcNow.AddHours(-1));
        var hidden = Report(tenant, aps.CorrelationId!.Value, DateTime.UtcNow.AddDays(-3));
        await using (var db = Context(tenant))
        {
            db.SensorStateReports.Add(hidden);
            await db.SaveChangesAsync();
        }

        var clamp = new CategoryReadContext();
        clamp.ClampMemberHistory();
        var store = new TombstoneStore(new SuppliedContextFactory(
            () => TestContexts.Context(database.AppConnectionString, tenant).ReadingFrom(reader: clamp, audit: User())));

        (await EraseStatusAsync(store, aps)).Should().BeTrue();

        (await StoredAsync(tenant, aps.Id, extras, report)).Should().Be((false, false, false));
        (await StoredAsync(tenant, aps.Id, extras, hidden.Id)).Report.Should().BeTrue();
    }

    /// <summary>Makes every erasure of a row of <paramref name="table"/> of <paramref name="tenant"/> fail in the database.</summary>
    private Task RefuseErasuresForAsync(Guid tenant, string table) =>
        NpgsqlTestCommands.ExecuteAsync(database.SuperuserConnectionString, $"""
            CREATE FUNCTION refuse_erasure_{tenant:N}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF OLD.tenant_id = '{tenant}'::uuid THEN
                    RAISE EXCEPTION 'erasure refused for the test';
                END IF;
                RETURN OLD;
            END $$;
            CREATE TRIGGER refuse_erasure_{tenant:N} BEFORE DELETE ON {table}
                FOR EACH ROW EXECUTE FUNCTION refuse_erasure_{tenant:N}();
            """);

    private static TestAuditActor User() => new() { SubjectName = "tester" };
}
