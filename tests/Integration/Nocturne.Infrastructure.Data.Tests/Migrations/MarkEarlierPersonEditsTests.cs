using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs the SQL of <c>MarkEarlierPersonEdits</c> as the migrator, which row level security binds, over rows whose edits
/// the change log recorded by the application's own interceptor and whose marks are then taken off.
/// </summary>
[Trait("Category", "Integration")]
public class MarkEarlierPersonEditsTests(MarkEarlierPersonEditsTests.Database database)
    : IClassFixture<MarkEarlierPersonEditsTests.Database>
{
    public sealed class Database() : MigratedDatabase("mark_earlier_edits");

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private readonly TestAuditActor _actor = new();

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.MigratorConnectionString, tenant, [new MutationAuditInterceptor()]).ActingAs(_actor);

    private void As(AuthType? type, Guid? token = null) =>
        (_actor.IsSystem, _actor.SubjectId, _actor.AuthType, _actor.TokenId) =
            (type is null, type is null ? null : Guid.NewGuid(), type?.ToString(), token);

    private static TempBasalEntity Basal(string id, string source = DataSources.GlookoConnector) => TempBasalMapper.ToEntity(new TempBasal
    {
        LegacyId = id,
        DataSource = source,
        StartTimestamp = Noon,
        EndTimestamp = Noon.AddSeconds(2096),
        Rate = 0.85,
        Origin = TempBasalOrigin.Scheduled,
    });

    private static TreatmentInsulinContext Insulin(Guid id) => new() { PatientInsulinId = id, InsulinName = "x", Dia = 4, Peak = 75 };

    private async Task<Guid> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"mark-{tenant:N}", "mark");
        return tenant;
    }

    private async Task StoreAsync<T>(Guid tenant, params T[] rows) where T : class, IV4TimeSeriesEntity
    {
        As(null);
        await using var context = Context(tenant);
        foreach (var row in rows)
        {
            row.TenantId = tenant;
            context.Add(row);
        }

        await context.SaveChangesAsync();
    }

    private async Task EditAsync<T>(Guid tenant, string id, Action<T> edit) where T : class, IV4TimeSeriesEntity
    {
        await using var context = Context(tenant);
        edit(await context.Set<T>().SingleAsync(row => row.LegacyId == id));
        await context.SaveChangesAsync();
    }

    private Task MarkAsync() => NpgsqlTestCommands.ExecuteAsync(database.MigratorConnectionString, MarkEarlierPersonEdits.MarkSql);

    private async Task<Dictionary<string, string>> MarksAsync(Guid tenant)
    {
        await using var context = Context(tenant);
        return (await context.TempBasals.AsNoTracking().ToListAsync())
            .ToDictionary(row => row.LegacyId!, row => string.Join(",", row.EditedFields ?? []));
    }

    [Fact]
    public async Task Each_value_of_a_temp_basal_that_a_person_set_and_that_the_row_still_holds_is_marked()
    {
        var tenant = await SeedAsync();
        await StoreAsync(tenant, Basal("rate"), Basal("length"), Basal("no end"), Basal("start"), Basal("moved"), Basal("origin"), Basal("tick"), Basal("app"),
            Basal("replaced"), Basal("untouched"), Basal("uploaded", "aaps"));

        As(AuthType.SessionCookie, Guid.NewGuid());
        await EditAsync<TempBasalEntity>(tenant, "rate", row => row.Rate = 0.3);
        await EditAsync<TempBasalEntity>(tenant, "length", row => row.EndTimestamp = Noon.AddMinutes(10));
        await EditAsync<TempBasalEntity>(tenant, "no end", row => row.EndTimestamp = null);
        await EditAsync<TempBasalEntity>(tenant, "start", row => row.Timestamp = Noon.AddMinutes(5));
        await EditAsync<TempBasalEntity>(tenant, "origin", row => row.Origin = nameof(TempBasalOrigin.Manual));
        await EditAsync<TempBasalEntity>(tenant, "moved", row =>
            (row.Timestamp, row.EndTimestamp) = (row.Timestamp.AddMinutes(30), row.EndTimestamp!.Value.AddMinutes(30)));
        await EditAsync<TempBasalEntity>(tenant, "tick", row => row.EndTimestamp = row.EndTimestamp!.Value.AddMilliseconds(-1));
        await EditAsync<TempBasalEntity>(tenant, "replaced", row => row.Rate = 0.3);
        await EditAsync<TempBasalEntity>(tenant, "uploaded", row => row.Rate = 0.3);
        As(AuthType.LegacyJwt, Guid.NewGuid());
        await EditAsync<TempBasalEntity>(tenant, "app", row => row.Rate = 0.3);
        As(null);
        await EditAsync<TempBasalEntity>(tenant, "replaced", row => row.Rate = 0.85);

        await MarkAsync();
        await MarkAsync();

        (await MarksAsync(tenant)).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["rate"] = "Rate", ["origin"] = "Rate",
            ["length"] = "EndTimestamp",
            ["no end"] = "EndTimestamp",
            ["start"] = "EndTimestamp,Timestamp",
            ["moved"] = "Timestamp",
            ["tick"] = "",
            ["app"] = "",
            ["replaced"] = "",
            ["untouched"] = "",
            ["uploaded"] = "",
        });
    }

    [Fact]
    public async Task The_amounts_of_the_other_records_are_marked()
    {
        var tenant = await SeedAsync();
        const string source = DataSources.GlookoConnector;
        await StoreAsync(tenant, BolusMapper.ToEntity(new Bolus { LegacyId = "r", DataSource = source, Timestamp = Noon, Insulin = 10, Duration = 60, InsulinType = "Humalog" }));
        await StoreAsync(tenant, CarbIntakeMapper.ToEntity(new CarbIntake { LegacyId = "r", DataSource = source, Timestamp = Noon, Carbs = 40 }));
        await StoreAsync(tenant, BasalInjectionMapper.ToEntity(new BasalInjection { LegacyId = "r", DataSource = source, Timestamp = Noon, Units = 20, InsulinContext = Insulin(Guid.NewGuid()) }));
        await StoreAsync(tenant, BGCheckMapper.ToEntity(new BGCheck { LegacyId = "r", DataSource = source, Timestamp = Noon, Glucose = 120 }));
        As(AuthType.SessionCookie, Guid.NewGuid());
        await EditAsync<BolusEntity>(tenant, "r", row => (row.Insulin, row.Timestamp, row.Duration, row.InsulinType) = (4.25, Noon.AddMinutes(1), null, "Fiasp"));
        await EditAsync<CarbIntakeEntity>(tenant, "r", row => (row.Carbs, row.AbsorptionTime) = (30.5, 240));
        await EditAsync<BasalInjectionEntity>(tenant, "r", row =>
            (row.Units, row.Notes, row.InsulinContextJson) = (24, "late", JsonSerializer.Serialize(Insulin(Guid.NewGuid()))));
        await EditAsync<BGCheckEntity>(tenant, "r", row => row.Glucose = 99);

        await MarkAsync();

        await using var context = Context(tenant);
        (await context.Boluses.AsNoTracking().SingleAsync()).EditedFields.Should().Equal("Duration", "Insulin", "InsulinType", "Timestamp");
        (await context.CarbIntakes.AsNoTracking().SingleAsync()).EditedFields.Should().Equal("AbsorptionTime", "Carbs");
        (await context.BasalInjections.AsNoTracking().SingleAsync()).EditedFields.Should().Equal("InsulinContext", "Notes", "Units");
        (await context.BGChecks.AsNoTracking().SingleAsync()).EditedFields.Should().Equal("Glucose");
    }

    [Fact]
    public async Task What_spreads_a_dose_is_marked_and_newer_settings_of_the_same_insulin_are_not()
    {
        var tenant = await SeedAsync();
        const string source = DataSources.GlookoConnector;
        var insulin = Insulin(Guid.NewGuid());
        await StoreAsync(tenant, new[] { "spread", "insulin", "settings", "cleared" }.Select(id => BolusMapper.ToEntity(new Bolus
        {
            LegacyId = id,
            DataSource = source,
            Timestamp = Noon,
            Insulin = 10,
            Programmed = 10,
            Delivered = 10,
            ImmediateInsulin = 2,
            InsulinContext = insulin,
        })).ToArray());
        await StoreAsync(tenant, CarbIntakeMapper.ToEntity(new CarbIntake { LegacyId = "r", DataSource = source, Timestamp = Noon, Carbs = 40 }));
        As(AuthType.SessionCookie, Guid.NewGuid());
        await EditAsync<BolusEntity>(tenant, "spread", row =>
            (row.BolusType, row.Programmed, row.Delivered, row.ImmediateInsulin) = ("Dual", 9, 8, 4));
        await EditAsync<BolusEntity>(tenant, "insulin", row => row.InsulinContextJson = JsonSerializer.Serialize(Insulin(Guid.NewGuid())));
        await EditAsync<BolusEntity>(tenant, "settings", row =>
            (row.InsulinType, row.InsulinContextJson) = ("other spelling", JsonSerializer.Serialize(insulin with { Peak = 55 })));
        await EditAsync<BolusEntity>(tenant, "cleared", row => row.ImmediateInsulin = null);
        await EditAsync<CarbIntakeEntity>(tenant, "r", row => row.CarbTime = 15);

        await MarkAsync();

        await using var context = Context(tenant);
        (await context.Boluses.AsNoTracking().ToListAsync())
            .ToDictionary(row => row.LegacyId!, row => string.Join(",", row.EditedFields ?? []))
            .Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["spread"] = "BolusType,Delivered,ImmediateInsulin,Programmed",
                ["insulin"] = "InsulinType",
                ["settings"] = "",
                ["cleared"] = "",
            });
        (await context.CarbIntakes.AsNoTracking().SingleAsync()).EditedFields.Should().Equal("CarbTime");
    }
}
