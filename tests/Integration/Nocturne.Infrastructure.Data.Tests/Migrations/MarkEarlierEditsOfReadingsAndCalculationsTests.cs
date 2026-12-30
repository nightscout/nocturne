using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>Runs the pass over edits that the audit log recorded as a build without the marks wrote them.</summary>
[Trait("Category", "Integration")]
public class MarkEarlierEditsOfReadingsAndCalculationsTests(MarkEarlierEditsOfReadingsAndCalculationsTests.Database database)
    : IClassFixture<MarkEarlierEditsOfReadingsAndCalculationsTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("mark_calculation_edits");

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"marks-{_tenant:N}", "Marks");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, _tenant, [new MutationAuditInterceptor()], _ => { });

    private static T Row<T>(string source = DataSources.TConnectSyncConnector) where T : V4TimeSeriesEntityBase, new() =>
        new() { Id = Guid.CreateVersion7(), Timestamp = Noon, DataSource = source, LegacyId = $"{Guid.NewGuid():N}" };

    private static TestAuditActor Person() => new() { SubjectId = Guid.NewGuid(), AuthType = "SessionCookie", TokenId = Guid.NewGuid() };

    /// <summary>Stores <paramref name="row"/>, saves <paramref name="edit"/> of it as <paramref name="actor"/>, and then what a sync writes.</summary>
    private async Task<T> EditAsync<T>(T row, TestAuditActor actor, Action<T> edit, Action<T>? sync = null) where T : class
    {
        await using var db = Context();
        db.Add(row);
        await db.ActingAs(new TestAuditActor { IsSystem = true }).SaveChangesAsync();
        edit(row);
        await db.ActingAs(actor).SaveChangesAsync();
        sync?.Invoke(row);
        await db.ActingAs(new TestAuditActor { IsSystem = true }).SaveChangesAsync();
        return row;
    }

    private async Task MarkAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(MarkEarlierEditsOfReadingsAndCalculations.MarkSql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> MarksAsync<T>(T row) where T : class, IPersonEditedEntity, IIdentified
    {
        await using var db = Context();
        return (await db.Set<T>().AsNoTracking().SingleAsync(e => e.Id == row.Id)).EditedFields is { } fields ? string.Join(',', fields) : null;
    }

    [Fact]
    public async Task A_field_that_still_holds_what_a_person_gave_it_is_marked()
    {
        var meter = await EditAsync(Row<MeterGlucoseEntity>(), Person(), r => r.Mgdl = 85, r => r.Device = "phone");
        var movedMeter = await EditAsync(Row<MeterGlucoseEntity>(), Person(), r => r.Timestamp = Noon.AddHours(3));
        var formula = await EditAsync(Row<CalibrationEntity>(), Person(), r => (r.Intercept, r.Timestamp) = (31000, Noon.AddHours(3)));
        var moved = await EditAsync(Row<BolusCalculationEntity>(), Person(), r => r.Timestamp = Noon.AddHours(3));
        var overwritten = await EditAsync(
            Row<BolusCalculationEntity>(), Person(), r => (r.CarbInput, r.CarbRatio) = (30, 8), r => r.CarbInput = 40);

        await MarkAsync();
        await MarkAsync();

        (await MarksAsync(meter)).Should().Be("Mgdl");
        (await MarksAsync(movedMeter)).Should().Be("Timestamp");
        (await MarksAsync(formula)).Should().Be("Slope,Timestamp");
        (await MarksAsync(moved)).Should().Be("Timestamp");
        (await MarksAsync(overwritten)).Should().Be("CarbRatio");
    }

    public static TheoryData<string, object> CalculationColumns => new()
    {
        { nameof(BolusCalculationEntity.BloodGlucoseInput), 170d }, { nameof(BolusCalculationEntity.BloodGlucoseInputSource), "Sensor" },
        { nameof(BolusCalculationEntity.CarbInput), 30d }, { nameof(BolusCalculationEntity.InsulinOnBoard), 2d },
        { nameof(BolusCalculationEntity.InsulinRecommendation), 6d }, { nameof(BolusCalculationEntity.InsulinRecommendationForCorrection), 2d },
        { nameof(BolusCalculationEntity.InsulinRecommendationForCarbs), 3d }, { nameof(BolusCalculationEntity.CarbRatio), 8d },
        { nameof(BolusCalculationEntity.CalculationType), "Manual" }, { nameof(BolusCalculationEntity.InsulinProgrammed), 6d },
        { nameof(BolusCalculationEntity.EnteredInsulin), 6d }, { nameof(BolusCalculationEntity.SplitNow), 50d },
        { nameof(BolusCalculationEntity.SplitExt), 50d }, { nameof(BolusCalculationEntity.PreBolus), 10d },
    };

    /// <summary>The pass gives an edit the mark that the same edit gets now.</summary>
    [Theory]
    [MemberData(nameof(CalculationColumns))]
    public async Task Every_column_of_a_calculation_gets_the_mark_of_its_field(string column, object value)
    {
        var property = typeof(BolusCalculationEntity).GetProperty(column)!;
        var row = await EditAsync(Row<BolusCalculationEntity>(), Person(), r => property.SetValue(r, value));

        await MarkAsync();

        var now = Row<BolusCalculationEntity>();
        Extensions.PersonEdits.Write(now, Person(), () => property.SetValue(now, value));
        (await MarksAsync(row)).Should().Be(now.EditedFields.Should().ContainSingle().Which);
    }

    [Fact]
    public async Task What_no_person_set_on_a_connectors_record_stays_unmarked()
    {
        BolusCalculationEntity[] rows =
        [
            await EditAsync(Row<BolusCalculationEntity>(), new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = "ApiKey" }, r => r.CarbInput = 30),
            await EditAsync(Row<BolusCalculationEntity>("manual"), Person(), r => r.CarbInput = 30),
            await EditAsync(Row<BolusCalculationEntity>(), Person(), r => r.Device = "phone"),
        ];

        await MarkAsync();

        foreach (var row in rows)
            (await MarksAsync(row)).Should().BeNull();
    }
}
