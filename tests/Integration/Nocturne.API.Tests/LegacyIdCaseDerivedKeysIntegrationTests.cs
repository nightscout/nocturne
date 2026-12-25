using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Rows a treatment with a uuid id wrote before uuid legacy ids were stored in lower case, put back in that
/// state by raw SQL and met by a start (<see cref="LegacyIdCaseStart"/>), against the keys and joins that reach them through another row: the suspension a
/// Pump Suspend keys by its id, the carbs a split meal keys by a hash of its id, the Note a treatment's
/// notes wrote beside its record, and the override span a treatment wrote.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class LegacyIdCaseDerivedKeysIntegrationTests : ApiIntegrationTestBase
{
    private readonly DateTime _t0 = AtMillisecond(DateTime.UtcNow.AddDays(-2));

    public LegacyIdCaseDerivedKeysIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_suspension_keyed_under_the_upper_case_of_its_suspend_stays_one_span_when_the_suspend_is_sent_again(bool sentUpper)
    {
        var tenant = await NewTenantAsync();
        var id = Guid.NewGuid().ToString();
        await StoreTreatmentsAsync(tenant, PumpSuspend(id));
        await StoreUpperAsync(tenant, "device_events", "legacy_id", id);
        await ExecuteAsync(
            """
            UPDATE state_spans SET original_id = @prefix || upper(substring(original_id from length(@prefix) + 1))
            WHERE tenant_id = @tenant AND original_id = @key
            """,
            ("prefix", PumpSuspensionSpanKeys.DeviceEventPrefix), ("tenant", tenant.TenantId),
            ("key", PumpSuspensionSpanKeys.OfDeviceEvent(id)));
        (await SuspensionKeysAsync(tenant)).Should().Equal(PumpSuspensionSpanKeys.DeviceEventPrefix + id.ToUpperInvariant());
        await LegacyIdCaseStart.RunAsync(Fixture.Services, tenant.TenantId);

        await StoreTreatmentsAsync(tenant, PumpSuspend(sentUpper ? id.ToUpperInvariant() : id));

        (await SuspensionKeysAsync(tenant)).Should().Equal(PumpSuspensionSpanKeys.OfDeviceEvent(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_split_meal_whose_carbs_were_keyed_by_the_upper_case_of_its_id_gives_one_carbs_row_when_sent_again(bool sentUpper)
    {
        var tenant = await NewTenantAsync();
        var id = Guid.NewGuid().ToString();
        await StoreV1TreatmentsAsync(tenant, PreBolusMeal(id));
        (await LiveKeysAsync(tenant, "carb_intakes", "legacy_id")).Should().Equal(PreBolusSplit.CarbsId(id));
        var beforeLowerCase = PreBolusSplit.CarbsIdLookupForms(id)[1];
        await StoreUpperAsync(tenant, "boluses", "legacy_id", id);
        await ExecuteAsync(
            "UPDATE carb_intakes SET legacy_id = @upper WHERE tenant_id = @tenant AND legacy_id = @current",
            ("upper", beforeLowerCase), ("tenant", tenant.TenantId), ("current", PreBolusSplit.CarbsId(id)));
        await LegacyIdCaseStart.RunAsync(Fixture.Services, tenant.TenantId);

        await StoreV1TreatmentsAsync(tenant, PreBolusMeal(sentUpper ? id.ToUpperInvariant() : id));

        (await LiveKeysAsync(tenant, "carb_intakes", "legacy_id")).Should().Equal(beforeLowerCase);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_bolus_and_its_Note_stored_under_the_upper_case_of_its_id_read_back_as_one_treatment_with_its_notes(
        bool bolusUpper, bool noteUpper)
    {
        var tenant = await NewTenantAsync();
        var id = Guid.NewGuid().ToString();
        await StoreTreatmentsAsync(tenant, new Treatment
        {
            Id = id,
            EventType = "Correction Bolus",
            Mills = _t0.ToMills(),
            Insulin = 1.5,
            Notes = "before lunch",
            EnteredBy = "AndroidAPS",
        });
        (await LiveKeysAsync(tenant, "notes", "legacy_id")).Should().Equal(id);
        if (bolusUpper)
            await StoreUpperAsync(tenant, "boluses", "legacy_id", id);
        if (noteUpper)
            await StoreUpperAsync(tenant, "notes", "legacy_id", id);
        await LegacyIdCaseStart.RunAsync(Fixture.Services, tenant.TenantId);

        var served = await ReadTreatmentsAsync(tenant);

        served.Should().ContainSingle();
        served[0].LegacyId.Should().Be(id);
        served[0].Insulin.Should().Be(1.5);
        served[0].Notes.Should().Be("before lunch");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_override_span_stored_under_the_upper_case_of_its_id_is_found_and_stays_one_span_when_sent_again(bool sentUpper)
    {
        var tenant = await NewTenantAsync();
        var id = Guid.NewGuid().ToString();
        await StoreTreatmentsAsync(tenant, Override(id, "Exercise"));
        await StoreUpperAsync(tenant, "state_spans", "original_id", id);
        await LegacyIdCaseStart.RunAsync(Fixture.Services, tenant.TenantId);

        await using (var scope = Scope(tenant))
            (await scope.ServiceProvider.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(id.ToUpperInvariant()))!
                .Reason.Should().Be("Exercise");

        await StoreTreatmentsAsync(tenant, Override(sentUpper ? id.ToUpperInvariant() : id, "Exercise"));

        (await LiveKeysAsync(tenant, "state_spans", "original_id")).Should().Equal(id);
    }

    private Treatment PumpSuspend(string id) => new()
    {
        Id = id,
        EventType = "Pump Suspend",
        Mills = _t0.ToMills(),
        EnteredBy = "AndroidAPS",
    };

    private Treatment PreBolusMeal(string id) => new()
    {
        Id = id,
        EventType = "Meal Bolus",
        Mills = _t0.ToMills(),
        Insulin = 2,
        Carbs = 30,
        PreBolus = 15,
        EnteredBy = "careportal",
    };

    private Treatment Override(string id, string reason) => new()
    {
        Id = id,
        EventType = TreatmentTypes.TemporaryOverride,
        Mills = _t0.ToMills(),
        Duration = 60,
        Reason = reason,
        EnteredBy = "Loop",
    };

    private static DateTime AtMillisecond(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "id-case-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Id case");
        return new TenantContext(id, slug, "Id case", true, false);
    }

    private AsyncServiceScope Scope(TenantContext tenant)
    {
        var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        return scope;
    }

    private async Task StoreTreatmentsAsync(TenantContext tenant, params Treatment[] treatments)
    {
        await using var scope = Scope(tenant);
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .CreateTreatmentsAsync(treatments, WriteOrigin.Live, default);
    }

    private async Task StoreV1TreatmentsAsync(TenantContext tenant, params Treatment[] treatments)
    {
        await using var scope = Scope(tenant);
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .CreateV1TreatmentsAsync(treatments, WriteOrigin.Live);
    }

    private async Task<List<Treatment>> ReadTreatmentsAsync(TenantContext tenant)
    {
        await using var scope = Scope(tenant);
        return [.. await scope.ServiceProvider.GetRequiredService<ITreatmentService>().GetTreatmentsAsync(count: 10)];
    }

    /// <summary>Puts <paramref name="id"/> back in the upper case a row held it in before uuid legacy ids were lowered.</summary>
    private Task StoreUpperAsync(TenantContext tenant, string table, string column, string id) =>
        ExecuteAsync(
            $"UPDATE {table} SET {column} = upper({column}) WHERE tenant_id = @tenant AND {column} = @id",
            ("tenant", tenant.TenantId), ("id", id));

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        (await conn.ExecuteAsync(sql, parameters)).Should().BePositive();
    }

    private async Task<List<string>> LiveKeysAsync(TenantContext tenant, string table, string column)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            $"SELECT {column} FROM {table} WHERE tenant_id = @tenant AND deleted_at IS NULL",
            r => r.GetString(0), ("tenant", tenant.TenantId));
    }

    private async Task<List<string>> SuspensionKeysAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            """
            SELECT original_id FROM state_spans
            WHERE tenant_id = @tenant AND deleted_at IS NULL AND NOT is_duplicate AND category = 'PumpMode'
              AND original_id LIKE 'pump-suspended-tx:%'
            """,
            r => r.GetString(0), ("tenant", tenant.TenantId));
    }
}
