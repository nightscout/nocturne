using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// Which row of a dose held under one uuid in two cases stays, and what it takes from the other. Against PostgreSQL under
/// the runtime role and Row Level Security.
/// </summary>
[Trait("Category", "Integration")]
public class LegacyIdCaseCopiesTests(LegacyIdCaseCopiesTests.Database database) : IClassFixture<LegacyIdCaseCopiesTests.Database>
{
    public sealed class Database() : MigratedDatabase("legacy_id_case_copies");

    private static readonly DateTime Day = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly string Uuid = "abcdef12-93b2-4f6e-8a57-1c2d3e4fabcd";

    private readonly ListLogger<LegacyIdCaseBackfill> _log = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_two_amounts_the_one_written_last_counts(bool upperLast)
    {
        var tenant = await TenantAsync();
        var (older, newer) = (Bolus(tenant, 3), Bolus(tenant, 2));
        await StoreAsync(tenant, upperLast ? (older, newer) : (newer, older), upperLast ? (20, 1) : (1, 20));

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().SingleAsync()).Should().Match<BolusEntity>(b => b.Id == newer.Id && b.Insulin == 2 && b.LegacyId == Uuid);
        (await db.Boluses.IgnoreQueryFilters().AsNoTracking().SingleAsync(b => b.Id == older.Id)).Should()
            .Match<BolusEntity>(b => b.DeletedAt != null && b.Insulin == 3, "the delete is a soft one");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_a_person_edited_goes_before_one_written_later(bool marked)
    {
        var tenant = await TenantAsync();
        var (edited, later) = (Bolus(tenant, 3), Bolus(tenant, 2));
        edited.EditedFields = marked ? [nameof(BolusEntity.Insulin)] : null;
        await StoreAsync(tenant, (edited, later), (20, 1));
        if (!marked)
            await AuditAsync(tenant, edited.Id, """{"Insulin":{"old":4,"new":3}}""");

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().SingleAsync()).Insulin.Should().Be(3);
    }

    /// <summary>The source wrote over the edit, or the person's request changed what no person sets.</summary>
    [Theory]
    [InlineData("""{"Insulin":{"old":4,"new":5}}""")]
    [InlineData("""{"PatientDeviceId":{"old":null,"new":"a"}}""")]
    public async Task An_edit_that_no_longer_stands_does_not_count(string changes)
    {
        var tenant = await TenantAsync();
        var (older, later) = (Bolus(tenant, 3), Bolus(tenant, 2));
        await StoreAsync(tenant, (older, later), (20, 1));
        await AuditAsync(tenant, older.Id, changes);

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().SingleAsync()).Insulin.Should().Be(2);
    }

    [Fact]
    public async Task Copies_of_two_sources_both_stay_and_keep_their_ids()
    {
        var tenant = await TenantAsync();
        var (one, other) = (Bolus(tenant, 3), Bolus(tenant, 2));
        other.DataSource = "another";
        await StoreAsync(tenant, (one, other), (20, 1));

        await RunAsync(tenant);
        await RunAsync(tenant);

        await using var conn = await database.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        (await conn.QueryAsync("SELECT legacy_id FROM boluses WHERE deleted_at IS NULL", r => r.GetString(0)))
            .Should().BeEquivalentTo(Uuid, Uuid.ToUpperInvariant());
        _log.Messages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, null, 1)]
    [InlineData("phone", "phone", 1)]
    [InlineData("phone", "rig", 2)]
    public async Task Copies_without_a_source_are_one_record_only_from_one_device(string? device, string? other, int live)
    {
        var tenant = await TenantAsync();
        var (a, b) = (Bolus(tenant, 3), Bolus(tenant, 2));
        (a.DataSource, b.DataSource, a.Device, b.Device) = (null, null, device, other);
        await StoreAsync(tenant, (a, b), (20, 1));

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().CountAsync()).Should().Be(live);
    }

    [Fact]
    public async Task What_only_the_deleted_copy_holds_is_kept_where_the_other_has_nothing()
    {
        var tenant = await TenantAsync();
        var (older, later) = (Bolus(tenant, 3), Bolus(tenant, 3));
        (older.SyncIdentifier, older.Duration, older.Programmed, older.BolusType) = ("sync-1", 60, 4, "Square");
        (older.AdditionalPropertiesJson, later.AdditionalPropertiesJson) = ("""{"a":1,"b":1,"duration":60}""", """{"b":2}""");
        older.WrittenLive = true;
        await StoreAsync(tenant, (older, later), (20, 1));

        await RunAsync(tenant);

        await using var db = Context(tenant);
        var kept = await db.Boluses.AsNoTracking().SingleAsync();
        kept.Should().Match<BolusEntity>(b => b.Id == later.Id && b.SyncIdentifier == "sync-1" && b.Duration == 60 && b.Programmed == 4
            && b.BolusType == "Square" && b.WrittenLive);
        kept.AdditionalPropertiesJson.Should().Be("""{"a": 1, "b": 2}""", "the length goes with the end of the row that has it");
    }

    /// <summary>What was programmed and delivered belongs to the amount it was sent with.</summary>
    [Fact]
    public async Task Parts_of_another_amount_are_not_taken()
    {
        var tenant = await TenantAsync();
        var (older, later) = (Bolus(tenant, 3), Bolus(tenant, 2));
        (older.Programmed, older.Delivered, older.Duration, older.BolusType, older.ImmediateInsulin) = (3, 3, 60, "Dual", 1);
        await StoreAsync(tenant, (older, later), (20, 1));

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().SingleAsync()).Should()
            .Match<BolusEntity>(b => b.Insulin == 2 && b.Programmed == null && b.Delivered == null && b.Duration == null
                && b.BolusType == null && b.ImmediateInsulin == null);
    }

    [Fact]
    public async Task Values_that_belong_together_are_taken_together_or_not_at_all()
    {
        var tenant = await TenantAsync();
        var (older, later) = (Bolus(tenant, 3), Bolus(tenant, 3));
        (older.InsulinType, older.InsulinContextJson) = ("old", """{"name":"old"}""");
        later.InsulinType = "new";
        await StoreAsync(tenant, (older, later), (20, 1));

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().SingleAsync()).Should().Match<BolusEntity>(b => b.InsulinType == "new" && b.InsulinContextJson == null);
    }

    [Fact]
    public async Task A_bolus_with_a_shape_of_its_own_takes_no_part_of_another()
    {
        var tenant = await TenantAsync();
        var (older, later) = (Bolus(tenant, 3), Bolus(tenant, 3));
        (older.Duration, older.BolusType, later.BolusType) = (60, "Square", "Normal");
        await StoreAsync(tenant, (older, later), (20, 1));

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().SingleAsync()).Should().Match<BolusEntity>(b => b.BolusType == "Normal" && b.Duration == null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_person_cleared_stays_cleared(bool marked)
    {
        var tenant = await TenantAsync();
        var (edited, later) = (Bolus(tenant, 3), Bolus(tenant, 3));
        (later.Programmed, later.Delivered) = (4, 4);
        edited.EditedFields = marked ? [nameof(BolusEntity.Programmed)] : null;
        await StoreAsync(tenant, (edited, later), (20, 1));
        if (!marked)
            await AuditAsync(tenant, edited.Id, """{"Programmed":{"old":4,"new":null}}""");

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().SingleAsync()).Should()
            .Match<BolusEntity>(b => b.Id == edited.Id && b.Programmed == null && b.Delivered == 4);
    }

    /// <summary>A running temp basal has no end, and a reading last sent as good has no status.</summary>
    [Fact]
    public async Task No_value_that_says_a_state_is_not_filled()
    {
        var tenant = await TenantAsync();
        var (stopped, running) = (Temp(tenant, Day.AddHours(1)), Temp(tenant, null));
        await StoreAsync(tenant, (stopped, running), (20, 1));
        var (bad, good) = (Reading(tenant), Reading(tenant));
        bad.SensorStatus = "failed";
        await StoreAsync(tenant, (bad, good), (20, 1));

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.TempBasals.AsNoTracking().SingleAsync()).Should().Match<TempBasalEntity>(t => t.Id == running.Id && t.EndTimestamp == null);
        (await db.SensorGlucose.AsNoTracking().SingleAsync()).Should().Match<SensorGlucoseEntity>(r => r.Id == good.Id && r.SensorStatus == null);
    }

    /// <summary>The copy and a dose of another source were one dose, which has to count once after it too.</summary>
    [Fact]
    public async Task A_dose_that_another_source_holds_too_counts_once()
    {
        var tenant = await TenantAsync();
        var (older, later) = (Bolus(tenant, 3), Bolus(tenant, 3));
        var other = Bolus(tenant, 3);
        other.DataSource = "another";
        await StoreAsync(tenant, (older, later), (20, 1), other);
        await LinkAsync(tenant, older.Id, other.Id);
        await LinkAsync(tenant, later.Id);

        await RunAsync(tenant);

        await using var db = Context(tenant);
        var live = await db.Boluses.AsNoTracking().ToListAsync();
        live.Select(b => b.Id).Should().BeEquivalentTo([later.Id, other.Id]);
        live.Count(b => !b.IsDuplicate).Should().Be(1);
    }

    [Fact]
    public async Task A_copy_is_not_deleted_when_the_dose_that_stays_cannot_be_linked()
    {
        var tenant = await TenantAsync();
        var (older, later) = (Bolus(tenant, 3), Bolus(tenant, 3));
        var other = Bolus(tenant, 3);
        other.DataSource = "another";
        await StoreAsync(tenant, (older, later), (20, 1), other);
        await LinkAsync(tenant, older.Id, other.Id);
        await LinkAsync(tenant, later.Id);

        await FluentActions.Awaiting(() => RunAsync(tenant, new LinkRefusal())).Should().ThrowAsync<Exception>();

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().CountAsync()).Should().Be(3);
        _log.Messages.Should().NotContain(m => m.StartsWith("Soft-deleted", StringComparison.Ordinal));

        await RunAsync(tenant);

        (await db.Boluses.AsNoTracking().CountAsync(b => !b.IsDuplicate)).Should().Be(1);
    }

    private sealed class LinkRefusal : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO linked_records", StringComparison.Ordinal)
                ? throw new InvalidOperationException("No link today.") : ValueTask.FromResult(result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO linked_records", StringComparison.Ordinal)
                ? throw new InvalidOperationException("No link today.") : ValueTask.FromResult(result);
    }

    /// <summary>A person edited the carbs of the first upload, and the bolus is the one of the second.</summary>
    [Fact]
    public async Task The_parts_of_a_meal_kept_from_two_uploads_stay_one_meal()
    {
        var tenant = await TenantAsync();
        var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var (bolus, laterBolus, carbs, laterCarbs) = (Bolus(tenant, 3), Bolus(tenant, 2), Carbs(tenant, 30), Carbs(tenant, 45));
        (bolus.CorrelationId, carbs.CorrelationId, laterBolus.CorrelationId, laterCarbs.CorrelationId) = (first, first, second, second);
        carbs.EditedFields = [nameof(CarbIntakeEntity.Carbs)];
        await StoreAsync(tenant, (bolus, laterBolus), (20, 1));
        await StoreAsync(tenant, (carbs, laterCarbs), (20, 1));

        await RunAsync(tenant);

        await using var db = Context(tenant);
        var (keptBolus, keptCarbs) = (await db.Boluses.AsNoTracking().SingleAsync(), await db.CarbIntakes.AsNoTracking().SingleAsync());
        (keptBolus.Insulin, keptCarbs.Carbs).Should().Be((2, 30));
        keptBolus.CorrelationId.Should().NotBeNull().And.Be(keptCarbs.CorrelationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Foods_go_over_to_carbs_that_have_none(bool hasOwn)
    {
        var tenant = await TenantAsync();
        var (older, later) = (Carbs(tenant, 30), Carbs(tenant, 45));
        await StoreAsync(tenant, (older, later), (20, 1));
        await using (var db = Context(tenant))
        {
            db.TreatmentFoods.Add(Food(tenant, older.Id, "old"));
            if (hasOwn)
                db.TreatmentFoods.Add(Food(tenant, later.Id, "own"));
            await db.SaveChangesAsync();
        }

        await RunAsync(tenant);

        await using var check = Context(tenant);
        (await check.CarbIntakes.AsNoTracking().SingleAsync()).Carbs.Should().Be(45);
        (await check.TreatmentFoods.AsNoTracking().Where(f => f.CarbIntakeId == later.Id).Select(f => f.Note).ToListAsync())
            .Should().Equal(hasOwn ? "own" : "old");
    }

    [Fact]
    public async Task An_open_span_takes_the_end_of_the_copy_and_a_span_the_copy_ended_stays_ended()
    {
        var tenant = await TenantAsync();
        var (ended, open) = (Span(tenant, Day, Day.AddHours(1)), Span(tenant, Day, null));
        var before = Span(tenant, Day.AddHours(-2), Day);
        before.SupersededById = ended.Id;
        await StoreAsync(tenant, (ended, open), (20, 1), before);

        await RunAsync(tenant);

        await using var db = Context(tenant);
        var spans = await db.StateSpans.AsNoTracking().OrderBy(s => s.StartTimestamp).ToListAsync();
        spans.Select(s => (s.Id, s.EndTimestamp, s.SupersededById)).Should().Equal(
            (before.Id, Day, open.Id), (open.Id, Day.AddHours(1), (Guid?)null));
    }

    [Fact]
    public async Task A_data_exclusion_that_a_person_left_open_takes_no_end_of_the_override_it_was()
    {
        var tenant = await TenantAsync();
        var (moved, sentAgain) = (Span(tenant, Day, null), Span(tenant, Day, Day.AddHours(1)));
        moved.Category = nameof(StateSpanCategory.DataExclusion);
        moved.EditedFields = [nameof(StateSpan.Category)];
        await StoreAsync(tenant, (moved, sentAgain), (20, 1));

        await RunAsync(tenant);

        await using var db = Context(tenant);
        var span = await db.StateSpans.AsNoTracking().SingleAsync();
        (span.Id, span.Category, span.EndTimestamp).Should().Be((moved.Id, nameof(StateSpanCategory.DataExclusion), (DateTime?)null));
    }

    [Fact]
    public async Task A_bolus_points_at_the_calculation_that_stays()
    {
        var tenant = await TenantAsync();
        var (older, later) = (Calculation(tenant), Calculation(tenant));
        var bolus = Bolus(tenant, 1);
        bolus.BolusCalculationId = older.Id;
        await StoreAsync(tenant, (older, later), (20, 1), bolus);

        await RunAsync(tenant);

        await using var db = Context(tenant);
        (await db.Boluses.AsNoTracking().SingleAsync()).BolusCalculationId.Should().Be(later.Id);
    }

    [Fact]
    public async Task Each_delete_writes_a_line_that_names_ids_and_no_amount()
    {
        var tenant = await TenantAsync();
        var (older, later) = (Bolus(tenant, 3.75), Bolus(tenant, 2.25));
        await StoreAsync(tenant, (older, later), (20, 1));

        await RunAsync(tenant);

        _log.Messages.Should().ContainSingle().Which.Should()
            .Contain(older.Id.ToString()).And.Contain(later.Id.ToString()).And.Contain("boluses").And.NotContain("3.75").And.NotContain("2.25");
    }

    private static BolusEntity Bolus(Guid tenant, double insulin) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = Day, Insulin = insulin, DataSource = "source" };

    private static CarbIntakeEntity Carbs(Guid tenant, double carbs) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = Day, Carbs = carbs, DataSource = "source" };

    private static BolusCalculationEntity Calculation(Guid tenant) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = Day, DataSource = "source" };

    private static TempBasalEntity Temp(Guid tenant, DateTime? end) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = Day, EndTimestamp = end, Rate = 1, Origin = "Algorithm", DataSource = "source" };

    private static SensorGlucoseEntity Reading(Guid tenant) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = Day, Mgdl = 100, DataSource = "source" };

    private static StateSpanEntity Span(Guid tenant, DateTime start, DateTime? end) => new()
    {
        Id = Guid.CreateVersion7(), TenantId = tenant, StartTimestamp = start, EndTimestamp = end, Source = "source",
        Category = nameof(StateSpanCategory.Override), State = "Custom",
    };

    private static TreatmentFoodEntity Food(Guid tenant, Guid carbs, string note) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, CarbIntakeId = carbs, Portions = 1, Carbs = 10, Note = note };

    /// <summary>
    /// Stores <paramref name="pair"/> under one uuid, the first in lower case and the second in upper case, each written that
    /// many hours ago. An entity is saved with its id in lower case, so the column is written after it.
    /// </summary>
    private async Task StoreAsync<T>(Guid tenant, (T Lower, T Upper) pair, (int Lower, int Upper) hoursAgo, params object[] others)
        where T : class, ILegacyIdentified
    {
        await using (var db = Context(tenant))
        {
            db.AddRange([.. others, pair.Lower, pair.Upper]);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var entity = db.Model.FindEntityType(typeof(T))!;
            var column = entity.FindProperty(nameof(ILegacyIdentified.LegacyId))!.GetColumnName();
            foreach (var (id, key, hours) in new[] { (pair.Lower.Id, Uuid, hoursAgo.Lower), (pair.Upper.Id, Uuid.ToUpperInvariant(), hoursAgo.Upper) })
            {
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE " + entity.GetTableName() + " SET " + column + " = {1}, sys_updated_at = now() - make_interval(hours => {2}) WHERE id = {0}",
                    id, key, hours);
            }
        }
    }

    private async Task LinkAsync(Guid tenant, params Guid[] boluses)
    {
        await using var db = Context(tenant);
        var rows = await db.Boluses.AsNoTracking().Where(b => boluses.Contains(b.Id)).ToListAsync();
        await new DuplicateLinker(db.AsFactory(), NullLogger<DuplicateLinker>.Instance)
            .DeduplicateBatchAsync(RecordType.Bolus, LinkedRecordTypes.InputsOf(RecordType.Bolus, rows));
    }

    private async Task AuditAsync(Guid tenant, Guid bolus, string changes)
    {
        await using var db = Context(tenant);
        db.MutationAuditLog.Add(new MutationAuditLogEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, EntityType = "Bolus", EntityId = bolus, Action = "update",
            ActorSubjectId = Guid.NewGuid(), AuthType = "SessionCookie", ChangesJson = changes, CreatedAt = DateTime.UtcNow.AddDays(-1),
        });
        await db.SaveChangesAsync();
    }

    private async Task RunAsync(Guid tenant, params IInterceptor[] interceptors)
    {
        await using var db = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>(TestContexts.Options(database.AppConnectionString)).AddInterceptors(interceptors).Options)
        {
            TenantId = tenant,
        };
        var backfill = new LegacyIdCaseBackfill(db.AsFactory(), 5_000, _log);
        for (TableWalkPosition? position = TableWalkPosition.Start; position is not null;)
            position = (await backfill.RunAsync(LegacyIdCaseScope.Records, position)).Next;
    }

    private async Task<Guid> TenantAsync()
    {
        var tenant = Guid.CreateVersion7();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"c{tenant:N}", "copies");
        return tenant;
    }

    private NocturneDbContext Context(Guid tenant) =>
        new(TestContexts.Options(database.AppConnectionString)) { TenantId = tenant };
}
