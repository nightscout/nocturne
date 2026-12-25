using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A start on a database an older release wrote gives every uuid legacy id its stored form before the API serves, so a
/// dose sent again is the dose already stored.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class LegacyIdCaseStartupPassIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dose_an_older_release_stored_in_upper_case_is_counted_once_when_it_is_sent_again_after_a_start(bool jobsKnown)
    {
        var tenant = await NewTenantAsync();
        var id = Guid.NewGuid().ToString();
        await StoreAsync(tenant, id);
        await using (var conn = await OpenPostgresAsync())
        {
            (await conn.ExecuteAsync(
                "UPDATE boluses SET legacy_id = upper(legacy_id) WHERE tenant_id = @tenant", ("tenant", tenant.TenantId))).Should().Be(1);
            await conn.ExecuteAsync("DELETE FROM job_ledger WHERE tenant_id = @tenant", ("tenant", tenant.TenantId));
        }

        if (jobsKnown)
            await LegacyIdCaseStart.RunAsync(Fixture.Services, tenant.TenantId);
        else
            await LegacyIdCaseStartupPass.RunAsync(Fixture.Services, CancellationToken.None);
        await StoreAsync(tenant, id.ToUpperInvariant());

        (await BolusIdsAsync(tenant)).Should().Equal(id);
        var ledger = Fixture.Services.GetRequiredService<IJobLedger>();
        foreach (var job in new[] { LegacyIdCaseBackfillJob.JobName, LegacyIdCaseProfileBackfillJob.JobName })
            (await ledger.FindAsync(job, tenant.TenantId, default))!.NextDueAt.Should().BeNull($"{job} is done");
    }

    [Fact]
    public async Task A_start_after_the_jobs_are_done_runs_neither_again()
    {
        var tenant = await NewTenantAsync();
        await LegacyIdCaseStart.RunAsync(Fixture.Services, tenant.TenantId);
        var ledger = Fixture.Services.GetRequiredService<IJobLedger>();
        var before = await ledger.FindAsync(LegacyIdCaseBackfillJob.JobName, tenant.TenantId, default);

        await LegacyIdCaseStartupPass.RunAsync(Fixture.Services, CancellationToken.None);

        (await ledger.FindAsync(LegacyIdCaseBackfillJob.JobName, tenant.TenantId, default)).Should().Be(before);
    }

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "id-start-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Id start");
        return new TenantContext(id, slug, "Id start", true, false);
    }

    private async Task StoreAsync(TenantContext tenant, string id)
    {
        await using var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
            [
                new Treatment
                {
                    Id = id,
                    EventType = "Correction Bolus",
                    Mills = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds(),
                    Insulin = 2,
                    EnteredBy = "Loop",
                },
            ],
            WriteOrigin.Live, default);
    }

    private async Task<List<string>> BolusIdsAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT legacy_id FROM boluses WHERE tenant_id = @tenant AND deleted_at IS NULL",
            r => r.GetString(0), ("tenant", tenant.TenantId));
    }
}
