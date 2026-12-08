using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using TreatmentModel = Nocturne.Core.Models.Treatment;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>aaps-icfg-insulin-repair</c> job links the AAPS boluses stored with an <c>icfg</c> and no patient
/// insulin to the insulin their label names, and clears the curve the legacy write invented for the
/// <c>icfg</c> from them and from the AAPS profile switches that carry it.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class AapsIcfgInsulinRepairJobIntegrationTests : ApiIntegrationTestBase
{
    private const string JobName = "aaps-icfg-insulin-repair";

    public AapsIcfgInsulinRepairJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private readonly DateTimeOffset _at =
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-90).ToUnixTimeMilliseconds());

    private TenantContext Main => new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    [Fact]
    public async Task It_links_the_unlinked_boluses_whose_label_names_an_insulin_and_leaves_the_others()
    {
        var other = await OtherTenantAsync();
        var (matched, unmatched, notAaps, noTimes, otherTenant) = (NewId(), NewId(), NewId(), NewId(), NewId());
        var name = "Fiasp-" + matched;
        await StoreAsync(Main,
            Bolus(matched, "AAPS", name), Bolus(unmatched, null, "Mystery-" + unmatched),
            Bolus(notAaps, "xDrip", name, "xDrip+"), Bolus(noTimes, "AAPS", name));
        await StoreAsync(other, Bolus(otherTenant, "AAPS", name));
        var fiasp = await AddInsulinAsync(Main, name);
        await InventCurveAsync(matched, unmatched, notAaps, noTimes, otherTenant);
        await ExecuteAsync($"UPDATE boluses SET insulin_context = jsonb_set(insulin_context, '{{Dia}}', '0') WHERE legacy_id = '{noTimes}'");
        var insulinsBefore = await InsulinCountAsync();
        var before = await BolusesAsync(matched, unmatched, notAaps, noTimes, otherTenant);

        await RunJobAsync(Main);

        var after = await BolusesAsync(matched, unmatched, notAaps, noTimes, otherTenant);
        after[matched].InsulinId.Should().Be(fiasp.Id.ToString());
        after[matched].Curve.Should().BeNull("AAPS sent no curve");
        after[unmatched].InsulinId.Should().Be(Guid.Empty.ToString(), "no insulin the person has carries the label");
        after[unmatched].Curve.Should().BeNull();
        foreach (var untouched in new[] { notAaps, noTimes, otherTenant })
            after[untouched].Should().Be(before[untouched], "{0} is not an AAPS dose of this tenant that holds an icfg insulin", untouched);
        foreach (var repaired in new[] { matched, unmatched })
        {
            after[repaired].Timing.Should().Be(before[repaired].Timing, "the icfg's own name, DIA, peak and concentration stay");
        }
        (await InsulinCountAsync()).Should().Be(insulinsBefore, "no insulin is made from a label");
    }

    [Fact]
    public async Task It_clears_the_invented_curve_of_an_aaps_profile_switch_and_no_other()
    {
        var (aaps, careportal) = (NewId(), NewId());
        await StoreAsync(Main, ProfileSwitch(aaps, _at, "openaps://AndroidAPS"), ProfileSwitch(careportal, _at.AddMinutes(30), "careportal"));
        await ExecuteAsync($$"""
            UPDATE profile_activations SET snapshot = jsonb_set(snapshot, '{Insulin,Curve}', '"rapid-acting"')
            WHERE legacy_id = ANY (@ids)
            """, [aaps, careportal]);
        var before = await ActivationCurvesAsync(aaps, careportal);
        before.Values.Should().OnlyContain(c => c == "rapid-acting");

        await RunJobAsync(Main);

        var after = await ActivationCurvesAsync(aaps, careportal);
        after[aaps].Should().BeNull();
        after[careportal].Should().Be("rapid-acting", "a context another source wrote is its own");
    }

    [Fact]
    public async Task A_second_run_changes_nothing()
    {
        var (matched, unmatched, aaps) = (NewId(), NewId(), NewId());
        var name = "Fiasp-" + matched;
        await StoreAsync(Main, Bolus(matched, "AAPS", name), Bolus(unmatched, "AAPS", "Mystery-" + unmatched),
            ProfileSwitch(aaps, _at, "openaps://AndroidAPS"));
        await AddInsulinAsync(Main, name);
        await InventCurveAsync(matched, unmatched);
        await RunJobAsync(Main);
        var first = await BolusesAsync(matched, unmatched);
        var firstActivation = await ActivationCurvesAsync(aaps);

        await RunJobAsync(Main);

        (await BolusesAsync(matched, unmatched)).Should().BeEquivalentTo(first);
        (await ActivationCurvesAsync(aaps)).Should().BeEquivalentTo(firstActivation);
    }

    [Fact]
    public void The_job_is_registered_for_every_tenant() =>
        Fixture.Services.GetServices<IScheduledJob>().Should().ContainSingle(j => j.Name == JobName)
            .Which.Enrolment.Should().Be(JobEnrolment.PerTenant);

    private async Task<V4Models.PatientInsulin> AddInsulinAsync(TenantContext tenant, string name)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        return await scope.ServiceProvider.GetRequiredService<IPatientInsulinRepository>().CreateAsync(
            new V4Models.PatientInsulin { Id = Guid.CreateVersion7(), Name = name, Role = V4Models.InsulinRole.Bolus, IsCurrent = true, Dia = 5, Peak = 55 },
            WriteOrigin.Live, default);
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..24];

    private TreatmentModel Bolus(string id, string? app, string label, string enteredBy = "openaps://AndroidAPS")
    {
        var properties = new Dictionary<string, object> { ["icfg"] = Icfg(label) };
        if (app is not null)
            properties["app"] = JsonSerializer.SerializeToElement(app);
        return new TreatmentModel
        {
            Id = id,
            EventType = "Correction Bolus",
            Mills = _at.ToUnixTimeMilliseconds(),
            Insulin = 1.5,
            EnteredBy = enteredBy,
            AdditionalProperties = properties,
        };
    }

    private static TreatmentModel ProfileSwitch(string id, DateTimeOffset at, string enteredBy) => new()
    {
        Id = id,
        EventType = "Profile Switch",
        Mills = at.ToUnixTimeMilliseconds(),
        Profile = "Default",
        EnteredBy = enteredBy,
        AdditionalProperties = new Dictionary<string, object> { ["icfg"] = Icfg("Fiasp") },
    };

    private static JsonElement Icfg(string label) => JsonSerializer.SerializeToElement(new
    {
        insulinLabel = label,
        insulinEndTime = 18000000L,
        insulinPeakTime = 3000000L,
        concentration = 1.0,
    });

    /// <summary>Writes the curve the legacy write gave every icfg into the rows, as a dose stored before the fix holds it.</summary>
    private Task InventCurveAsync(params string[] legacyIds) =>
        ExecuteAsync(
            "UPDATE boluses SET insulin_context = jsonb_set(insulin_context, '{Curve}', '\"rapid-acting\"') WHERE legacy_id = ANY (@ids)",
            legacyIds);

    private async Task<TenantContext> OtherTenantAsync()
    {
        var slug = "icfg-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Icfg");
        return new TenantContext(id, slug, "Icfg", true, false);
    }

    private async Task StoreAsync(TenantContext tenant, params TreatmentModel[] treatments)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .CreateTreatmentsAsync(treatments, WriteOrigin.Live, default);
    }

    private async Task RunJobAsync(TenantContext tenant)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, $"job:{JobName}");
        var job = scope.ServiceProvider.GetServices<IScheduledJob>().Single(j => j.Name == JobName);
        (await job.RunAsync(new JobRun(tenant, null, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default))
            .Should().Be(JobOutcome.Done);
    }

    private sealed record BolusRow(string? InsulinId, string? Curve, string? Timing, DateTime Stamp);

    private async Task<Dictionary<string, BolusRow>> BolusesAsync(params string[] legacyIds)
    {
        var rows = await QueryAsync(
            """
            SELECT legacy_id, insulin_context ->> 'PatientInsulinId', insulin_context ->> 'Curve',
                   concat_ws('|', insulin_context ->> 'InsulinName', insulin_context ->> 'Dia', insulin_context ->> 'Peak', insulin_context ->> 'Concentration'),
                   sys_updated_at
            FROM boluses WHERE legacy_id = ANY (@ids)
            """,
            r => (r.GetString(0), new BolusRow(Text(r, 1), Text(r, 2), Text(r, 3), r.GetDateTime(4))),
            ("ids", legacyIds));
        rows.Should().HaveCount(legacyIds.Length, "each id holds one row");
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }

    private async Task<Dictionary<string, string?>> ActivationCurvesAsync(params string[] legacyIds)
    {
        var rows = await QueryAsync(
            "SELECT legacy_id, snapshot -> 'Insulin' ->> 'Curve' FROM profile_activations WHERE legacy_id = ANY (@ids)",
            r => (r.GetString(0), Text(r, 1)), ("ids", legacyIds));
        rows.Should().HaveCount(legacyIds.Length, "each id holds one row");
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }

    private async Task<long> InsulinCountAsync() =>
        (await QueryAsync("SELECT count(*) FROM patient_insulins", r => r.GetInt64(0))).Single();

    private static string? Text(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private async Task ExecuteAsync(string sql, string[]? legacyIds = null)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(sql, legacyIds is null ? [] : [("ids", legacyIds)]);
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(sql, read, parameters);
    }
}
