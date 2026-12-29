using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A large newest-first page of <see cref="V4ToLegacyProjectionService.GetProjectedTreatmentsAsync"/> is read back to
/// where it probably starts, and is the page the unlimited read, which never does that, begins with. A count reads
/// the same treatments in pages, whatever their size.
/// </summary>
[Trait("Category", "Integration")]
public class TreatmentPageFromAStartPostgresTests(TreatmentPageFromAStartPostgresTests.Database database)
    : IClassFixture<TreatmentPageFromAStartPostgresTests.Database>
{
    private static readonly DateTime Newest = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("treatment_page_start");

    /// <summary>The page reads of the notes table, by whether each had a lower time bound.</summary>
    private sealed class NotePages : DbCommandInterceptor
    {
        public List<bool> Bounded { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM notes AS", StringComparison.Ordinal)
                && command.CommandText.Contains("LIMIT", StringComparison.Ordinal))
                Bounded.Add(command.CommandText.Contains(".timestamp >= ", StringComparison.Ordinal));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>The reads of boluses that are hidden as copies.</summary>
    private sealed class HiddenBolusReads : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Regex.IsMatch(command.CommandText, @"FROM boluses AS (\w+)\s+WHERE [^\n]*(?<!NOT \()\b\1\.is_duplicate"))
                Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>The lower time bound of each page read of the notes table.</summary>
    private sealed class NoteStarts : DbCommandInterceptor
    {
        public List<DateTime> Starts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM notes AS", StringComparison.Ordinal)
                && command.CommandText.Contains("LIMIT", StringComparison.Ordinal))
                Starts.Add(command.Parameters.Cast<DbParameter>().Select(p => p.Value).OfType<DateTime>().Min());
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private NocturneDbContext Context(Guid tenant, params IInterceptor[] interceptors) =>
        TestContexts.Context(database.AppConnectionString, tenant, interceptors);

    private V4ToLegacyProjectionService Projection(Guid tenant, params IInterceptor[] interceptors)
    {
        var contexts = new SuppliedContextFactory(() => Context(tenant, interceptors));
        var linker = Mock.Of<IDuplicateLinker>();
        var audit = new TestAuditActor();
        var foods = new Mock<ITreatmentFoodService>();
        foods.Setup(f => f.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return new V4ToLegacyProjectionService(
            TestLegacyRepositories.Of(
                boluses: new BolusRepository(contexts, linker, audit, NullLogger<BolusRepository>.Instance),
                carbIntakes: new CarbIntakeRepository(contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance),
                bgChecks: new BGCheckRepository(contexts, linker, audit, NullLogger<BGCheckRepository>.Instance),
                notes: new NoteRepository(contexts, linker, audit, NullLogger<NoteRepository>.Instance),
                deviceEvents: new DeviceEventRepository(contexts, linker, audit, NullLogger<DeviceEventRepository>.Instance),
                tempBasals: new TempBasalRepository(contexts, linker, audit, NullLogger<TempBasalRepository>.Instance),
                bolusCalculations: new BolusCalculationRepository(contexts, linker, audit, NullLogger<BolusCalculationRepository>.Instance),
                profileActivations: ProfileActivationTestDeps.Repository(contexts)),
            foods.Object,
            contexts,
            NullLogger<V4ToLegacyProjectionService>.Instance);
    }

    private async Task<Guid> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(database.MigratorConnectionString);
        await connection.OpenAsync();
        await connection.SeedTenantAsync(tenant, $"page-{tenant:N}", "treatment-page-test");
        return tenant;
    }

    /// <summary>
    /// <paramref name="doses"/> temp basals and boluses five minutes apart, two of them at each fifth instant. Every
    /// ninth dose is the bolus of a meal, whose carbs come up to two days before it or a day after it, and every
    /// eleventh has a note of its treatment. Every third meal has a second, larger bolus 30 hours before the first. Another note and carb intake stand alone every few hours, back to well
    /// before the first dose.
    /// </summary>
    private async Task SeedAsync(Guid tenant, int doses)
    {
        await using var db = Context(tenant);
        for (var i = 0; i < doses; i++)
        {
            var at = Newest.AddMinutes(-5 * i);
            var key = $"dose-{i}";
            if (i % 3 == 0)
            {
                var meal = i % 9 == 0 ? Guid.CreateVersion7() : (Guid?)null;
                db.Boluses.Add(new BolusEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    LegacyId = key,
                    Timestamp = at,
                    Insulin = 1 + i % 4,
                    CorrelationId = meal,
                });
                if (meal is not null)
                {
                    db.CarbIntakes.Add(new CarbIntakeEntity
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenant,
                        LegacyId = key,
                        CorrelationId = meal,
                        Carbs = 20 + i % 7,
                        Timestamp = at.AddHours(i % 72 - 48),
                    });
                    if (i % 18 == 0)
                    {
                        // The extended part of a Combo Bolus, some of them moved away from their dose.
                        db.TempBasals.Add(new TempBasalEntity
                        {
                            Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = key, CorrelationId = meal, Rate = 1, ExtendedBolusRate = 1,
                            Origin = "ExtendedBolus", Timestamp = at.AddHours(i % 4 == 0 ? 0 : -10), EndTimestamp = at.AddHours(i % 4 == 0 ? 1 : -9),
                        });
                    }
                    if (i % 27 == 0)
                    {
                        db.Boluses.Add(new BolusEntity
                        {
                            Id = Guid.CreateVersion7(),
                            TenantId = tenant,
                            LegacyId = $"larger-{i}",
                            CorrelationId = meal,
                            Insulin = 9,
                            Timestamp = at.AddHours(-30),
                        });
                    }
                }
            }
            else
            {
                db.TempBasals.Add(new TempBasalEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    LegacyId = key,
                    Timestamp = at,
                    EndTimestamp = at.AddMinutes(5),
                    Rate = i % 5 * 0.1,
                    Origin = "Algorithm",
                });
            }

            if (i % 5 == 0)
            {
                db.Boluses.Add(new BolusEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    LegacyId = $"same-time-{i}",
                    Timestamp = at,
                    Insulin = 0.1,
                });
            }

            if (i % 11 == 0)
                db.Notes.Add(Note(tenant, key, at));
        }

        for (var i = 0; i < 400; i++)
        {
            var at = Newest.AddHours(-3 * i);
            db.Notes.Add(Note(tenant, $"note-{i}", at));
            db.CarbIntakes.Add(new CarbIntakeEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                LegacyId = $"carbs-{i}",
                Timestamp = at.AddMinutes(1),
                Carbs = 5,
            });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Makes each two of the newest <paramref name="count"/> temp basals one group served once, though neither is flagged.</summary>
    private async Task PairTempBasalsAsync(Guid tenant, int count)
    {
        await using var db = Context(tenant);
        var newest = db.TempBasals.OrderByDescending(t => t.Timestamp).Take(count).ToList();
        foreach (var pair in newest.Chunk(2))
        {
            var group = Guid.CreateVersion7();
            pair[1].SysCreatedAt = pair[0].SysCreatedAt.AddDays(-1);
            db.LinkedRecords.AddRange(pair.Select((t, i) => new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                CanonicalId = group,
                RecordType = RecordTypeKeys.Key(RecordType.TempBasal),
                RecordId = t.Id,
                SourceTimestamp = t.Timestamp.ToMills(),
                DataSource = $"source-{i}",
                IsPrimary = i == 0,
            }));
        }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Makes two records one group, served as <paramref name="primary"/> under the id of <paramref name="first"/>, with
    /// the flag of each as given.
    /// </summary>
    private async Task GroupAsync<TEntity>(
        Guid tenant, RecordType type, (TEntity Row, bool Flagged) first, (TEntity Row, bool Flagged) primary)
        where TEntity : class, IObservationTimestamped, IDuplicateFlagged, ISystemTimestamped
    {
        await using var db = Context(tenant);
        db.AddRange(first.Row, primary.Row);
        var group = Guid.CreateVersion7();
        db.LinkedRecords.AddRange(new[] { first.Row, primary.Row }.Select((row, i) => new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            CanonicalId = group,
            RecordType = RecordTypeKeys.Key(type),
            RecordId = row.Id,
            SourceTimestamp = row.Timestamp.ToMills(),
            DataSource = $"source-{i}",
            IsPrimary = i == 1,
        }));
        await db.SaveChangesAsync();
        foreach (var (row, flagged) in new[] { first, primary })
        {
            var arrived = Newest.AddDays(row.Id == first.Row.Id ? -1 : 0);
            await db.Set<TEntity>().Where(e => e.Id == row.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.IsDuplicate, flagged)
                .SetProperty(e => e.SysCreatedAt, arrived));
        }
    }

    private static BolusEntity BolusRow(Guid tenant, string key, DateTime at, Guid? meal = null) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = key, Timestamp = at, Insulin = 7, CorrelationId = meal };

    private static CarbIntakeEntity CarbRow(Guid tenant, string key, DateTime at, Guid? meal = null) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = key, Timestamp = at, Carbs = 77, CorrelationId = meal };

    private static NoteEntity Note(Guid tenant, string key, DateTime at) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant, LegacyId = key, Timestamp = at, Text = $"note of {key}" };

    private static async Task<List<string>> ReadAsync(
        V4ToLegacyProjectionService projection, int limit, int take, DateTime? from = null, DateTime? to = null) =>
        [.. (await projection.GetProjectedTreatmentsAsync(new LegacyTreatmentRange(from, to, limit, Descending: true)))
            .Take(take).Select(t => JsonSerializer.Serialize(t))];

    [Theory]
    [InlineData(200)]
    [InlineData(233)]
    [InlineData(500)]
    [InlineData(1000)]
    public async Task AFullPageIsReadFromItsStartAndIsWhatTheUnlimitedReadBeginsWith(int limit)
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 1500);
        var notes = new NotePages();

        var page = await ReadAsync(Projection(tenant, notes), limit, limit);

        page.Should().HaveCount(limit);
        page.Should().Equal(await ReadAsync(Projection(tenant), int.MaxValue, limit));
        notes.Bounded.Should().Equal(true);
    }

    [Fact]
    public async Task APageInsideAWindowIsWhatTheUnlimitedReadOfThatWindowBeginsWith()
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 1500);
        var (from, to) = (Newest.AddDays(-3), Newest.AddDays(-1));
        var filtered = new NoteStarts();

        var page = await ReadAsync(Projection(tenant, filtered), 300, 300, from, to);

        page.Should().HaveCount(300).And.Equal(await ReadAsync(Projection(tenant), int.MaxValue, 300, from, to));
        filtered.Starts.Should().ContainSingle().Which.Should().BeAfter(from);
    }

    /// <summary>Its carbs lie before where the page would start, and only live halves are looked up apart.</summary>
    [Fact]
    public async Task APageWithDeletedTreatmentsServesADeletedMealWhole()
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 1500);
        var (meal, bolus) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var db = Context(tenant))
        {
            db.Boluses.Add(new BolusEntity
            {
                Id = bolus,
                TenantId = tenant,
                Timestamp = Newest.AddMinutes(-10),
                Insulin = 2,
                CorrelationId = meal,
                DeletedAt = Newest,
            });
            db.CarbIntakes.Add(new CarbIntakeEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                Timestamp = Newest.AddDays(-10),
                Carbs = 30,
                CorrelationId = meal,
                DeletedAt = Newest,
            });
            await db.SaveChangesAsync();
        }

        var page = await Projection(tenant).GetProjectedTreatmentsAsync(
            new LegacyTreatmentRange(null, null, 300, Descending: true, IncludeDeleted: true));

        var deleted = page.Should().ContainSingle(t => t.IsValid == false).Subject;
        (deleted.Id, deleted.Insulin, deleted.Carbs).Should().Be((bolus.ToString(), 2d, 30d));
    }

    [Fact]
    public async Task TooFewDosesForAPageReadEveryTableToTheLimit()
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 100);
        var notes = new NotePages();

        var page = await ReadAsync(Projection(tenant, notes), 300, 300);

        page.Should().HaveCount(300).And.Equal(await ReadAsync(Projection(tenant), int.MaxValue, 300));
        notes.Bounded.Should().Equal(false);
    }

    [Fact]
    public async Task APageItsStartDoesNotFillIsReadToTheLimitOfEveryTable()
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 1500);
        await PairTempBasalsAsync(tenant, count: 800);
        var notes = new NotePages();

        var page = await ReadAsync(Projection(tenant, notes), 500, 500);

        page.Should().HaveCount(500).And.Equal(await ReadAsync(Projection(tenant), int.MaxValue, 500));
        notes.Bounded.Should().Equal(true, false);
    }

    /// <summary>The kinds of group <see cref="HidePrimaryAsync"/> seeds.</summary>
    public static readonly TheoryData<string> HiddenPrimaries =
    [
        "a dose whose other record is before the start",
        "a temp basal whose other record is before the start",
        "carbs whose bolus is before the start",
        "a bolus whose carbs are before the start",
        "a bolus whose carbs and their other record are before the start",
        "carbs that move past the window, with a bolus before the start",
        "carbs whose bolus is before the start and hidden too",
        "a dose whose other record is before the window",
        "a dose whose other record is after the window",
    ];

    /// <summary>
    /// Seeds a group whose primary is flagged, so reads reach it only through the other record, which is not. A page
    /// of 300 starts about a day before the newest dose.
    /// </summary>
    /// <returns>The window to read.</returns>
    private async Task<(DateTime? From, DateTime? To)> HidePrimaryAsync(Guid tenant, string flagged)
    {
        var (inside, before) = (Newest.AddHours(-2).AddSeconds(30), Newest.AddDays(-3).AddSeconds(30));
        var (apart, meal) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        DateTime? from = null, to = null;
        object? partner = null;
        switch (flagged)
        {
            case "a dose whose other record is before the start":
                await GroupAsync(tenant, RecordType.Bolus,
                    (BolusRow(tenant, "first", before), false), (BolusRow(tenant, "primary", inside), true));
                break;
            case "a temp basal whose other record is before the start":
                TempBasalEntity Temp(string key, DateTime at) => new()
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    LegacyId = key,
                    Timestamp = at,
                    EndTimestamp = at.AddMinutes(5),
                    Rate = 7,
                    Origin = "Algorithm",
                };
                await GroupAsync(tenant, RecordType.TempBasal, (Temp("first", before), false), (Temp("primary", inside), true));
                break;
            case "carbs whose bolus is before the start":
                partner = BolusRow(tenant, "partner", before, meal);
                await GroupAsync(tenant, RecordType.CarbIntake,
                    (CarbRow(tenant, "first", inside, apart), false), (CarbRow(tenant, "primary", inside, meal), true));
                break;
            case "a bolus whose carbs are before the start":
                partner = CarbRow(tenant, "partner", before, meal);
                await GroupAsync(tenant, RecordType.Bolus,
                    (BolusRow(tenant, "first", inside, apart), false), (BolusRow(tenant, "primary", inside, meal), true));
                break;
            case "a bolus whose carbs and their other record are before the start":
                partner = BolusRow(tenant, "partner", inside, meal);
                await GroupAsync(tenant, RecordType.CarbIntake,
                    (CarbRow(tenant, "first", before, apart), false), (CarbRow(tenant, "primary", before, meal), true));
                break;
            case "carbs whose bolus is before the start and hidden too":
                await GroupAsync(tenant, RecordType.CarbIntake,
                    (CarbRow(tenant, "first", inside, apart), false), (CarbRow(tenant, "primary", inside, meal), true));
                await GroupAsync(tenant, RecordType.Bolus,
                    (BolusRow(tenant, "partner-first", before), false), (BolusRow(tenant, "partner", before, meal), true));
                break;
            case "a dose whose other record is before the window":
                from = before.AddMinutes(1);
                await GroupAsync(tenant, RecordType.Bolus,
                    (BolusRow(tenant, "first", before), false), (BolusRow(tenant, "primary", inside), true));
                break;
            case "a dose whose other record is after the window":
                to = inside.AddMinutes(1);
                await GroupAsync(tenant, RecordType.Bolus,
                    (BolusRow(tenant, "first", inside.AddMinutes(2)), false), (BolusRow(tenant, "primary", inside), true));
                break;
            default:
                to = inside.AddMinutes(1);
                partner = BolusRow(tenant, "partner", before, meal);
                await GroupAsync(tenant, RecordType.CarbIntake,
                    (CarbRow(tenant, "first", inside, apart), false), (CarbRow(tenant, "primary", inside.AddMinutes(2), meal), true));
                break;
        }

        if (partner is not null)
        {
            await using var db = Context(tenant);
            db.Add(partner);
            await db.SaveChangesAsync();
        }

        return (from, to);
    }

    [Theory]
    [MemberData(nameof(HiddenPrimaries))]
    public async Task APageNearAWronglyFlaggedPrimaryIsWhatTheUnlimitedReadBeginsWith(string flagged)
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 1500);
        var (from, to) = await HidePrimaryAsync(tenant, flagged);
        var (notes, hidden) = (new NotePages(), new HiddenBolusReads());

        var page = await ReadAsync(Projection(tenant, notes, hidden), 300, 300, from, to);

        page.Should().HaveCount(300).And.Equal(await ReadAsync(Projection(tenant), int.MaxValue, 300, from, to));
        notes.Bounded.Should().Equal(true);
        hidden.Count.Should().BeGreaterThan(1);
    }

    [Theory]
    [MemberData(nameof(HiddenPrimaries))]
    public async Task ACountInPagesNearAWronglyFlaggedPrimaryIsTheLengthOfTheUnlimitedRead(string flagged)
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 300);
        var (from, to) = await HidePrimaryAsync(tenant, flagged);
        var projection = Projection(tenant);
        projection.CountPageSize = 40;
        var counted = new List<string>();

        var count = await projection.CountMatchingTreatmentsAsync(from, to, includeDeleted: false, treatment =>
        {
            counted.Add(JsonSerializer.Serialize(treatment));
            return true;
        });

        counted.Should().BeEquivalentTo(await ReadAsync(Projection(tenant), int.MaxValue, int.MaxValue, from, to));
        count.Should().Be(counted.Count);
    }

    [Fact]
    public async Task APageWithRightlyFlaggedCopiesIsReadFromItsStart()
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 1500);
        var (inside, before) = (Newest.AddHours(-2).AddSeconds(30), Newest.AddDays(-3).AddSeconds(30));
        var meal = Guid.CreateVersion7();
        await GroupAsync(tenant, RecordType.Bolus,
            (BolusRow(tenant, "first", before, meal), true), (BolusRow(tenant, "primary", inside, meal), false));
        await GroupAsync(tenant, RecordType.CarbIntake,
            (CarbRow(tenant, "first", inside, meal), true), (CarbRow(tenant, "primary", before, meal), false));
        var (notes, hidden) = (new NotePages(), new HiddenBolusReads());

        var page = await ReadAsync(Projection(tenant, notes, hidden), 300, 300);

        page.Should().HaveCount(300).And.Equal(await ReadAsync(Projection(tenant), int.MaxValue, 300));
        notes.Bounded.Should().Equal(true);
        hidden.Count.Should().Be(1, "only the check for a wrong flag reads the copies");
    }

    [Theory]
    [InlineData(199, true)]
    [InlineData(300, false)]
    public async Task ASmallPageAndAnOldestFirstPageAreNotReadFromAStart(int limit, bool descending)
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 1000);
        var notes = new NotePages();

        await Projection(tenant, notes).GetProjectedTreatmentsAsync(new LegacyTreatmentRange(null, null, limit, descending));

        notes.Bounded.Should().Equal(false);
    }

    /// <summary>Deletes the doses of every second meal, and each of its carbs, and every third note.</summary>
    private async Task DeleteSomeAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        var meals = db.Boluses.Where(b => b.CorrelationId != null).Select(b => b.CorrelationId).Distinct().ToList()
            .Order().Where((_, i) => i % 2 == 0).ToHashSet();
        foreach (var bolus in db.Boluses.ToList().Where(b => meals.Contains(b.CorrelationId)))
            bolus.DeletedAt = Newest;
        foreach (var carbs in db.CarbIntakes.ToList().Where(c => c.CorrelationId != null && meals.Contains(c.CorrelationId)))
            carbs.DeletedAt = Newest;
        foreach (var note in db.Notes.OrderBy(n => n.Timestamp).ToList().Where((_, i) => i % 3 == 0))
            note.DeletedAt = Newest;
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(40, false)]
    [InlineData(5_000, false)]
    [InlineData(40, true)]
    public async Task ACountInPagesIsTheLengthOfTheUnlimitedRead(int pageSize, bool includeDeleted)
    {
        var tenant = await TenantAsync();
        await SeedAsync(tenant, doses: 300);
        if (includeDeleted)
            await DeleteSomeAsync(tenant);
        var projection = Projection(tenant);
        projection.CountPageSize = pageSize;

        (DateTime?, DateTime?)[] windows = pageSize <= 2
            ? [(Newest.AddHours(-9), Newest.AddHours(-3))]
            : [(null, null), (Newest.AddHours(-20), Newest.AddHours(-3)), (Newest.AddHours(-20), null), (null, Newest.AddHours(-3))];
        foreach (var (from, to) in windows)
        {
            List<Treatment> all =
            [
                .. await projection.GetProjectedTreatmentsAsync(
                    new LegacyTreatmentRange(from, to, int.MaxValue, Descending: true, includeDeleted)),
            ];
            var counted = new List<string>();

            var count = await projection.CountMatchingTreatmentsAsync(from, to, includeDeleted, treatment =>
            {
                counted.Add(JsonSerializer.Serialize(treatment));
                return treatment.Carbs > 0;
            });

            counted.Should().BeEquivalentTo(all.Select(t => JsonSerializer.Serialize(t)));
            count.Should().Be(all.Count(t => t.Carbs > 0)).And.BePositive();
        }
    }
}
